"""Stage, verify and apply the C# project-history update to an existing Windows package."""
import argparse
import copy
import hashlib
import json
import os
from pathlib import Path
import shutil
import stat
import struct
import subprocess
import uuid
import zipfile


ROOT = Path(__file__).resolve().parents[1]
HOST = "launcher/resources/host"
PORTABLE = "builder-resources/portable"
CORE = "TrainerStudio.Core"
PLAYERS = ["resources/host", *["resources/host/workers/" + worker for worker in ("memory", "memory-x86", "script")]]
PROJECTS = [("app", "TrainerStudio.App", "TrainerStudio", ""), ("maker", "TrainerStudio.MakerHost", "TrainerStudio.MakerHost", HOST)]
SNAPSHOTS = ("TrainerStudio.Core", "TrainerStudio.App/Services", "TrainerStudio.MakerHost", "Shared")


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def contained(root, relative):
    path = root / relative
    require(not Path(relative).is_absolute() and path != root and path.resolve().is_relative_to(root),
            f"Path leaves {root}: {relative}")
    for part in [path, *path.parents]:
        if part == root.parent:
            break
        if part.exists():
            require(not part.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT, f"Linked path: {part}")
    return path


def digest(stream):
    h = hashlib.sha256()
    while chunk := stream.read(1024 * 1024):
        h.update(chunk)
    return h.hexdigest()


def sha(path):
    with path.open("rb") as stream:
        return digest(stream)


def save(path, data):
    path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")


def metadata_stream(data, origin, wanted):
    require(data[origin:origin + 4] == b"BSJB", "Invalid CLR metadata header.")
    cursor = origin + 16 + struct.unpack_from("<I", data, origin + 12)[0]
    count = struct.unpack_from("<H", data, cursor + 2)[0]
    cursor += 4
    for _ in range(count):
        offset, size = struct.unpack_from("<II", data, cursor)
        end = data.index(0, cursor + 8)
        if data[cursor + 8:end] == wanted:
            return origin + offset, size
        cursor = (end + 4) & ~3
    raise ValueError(f"Missing CLR metadata stream {wanted!r}")


def memory_image(dll):
    # The Memory library is compiled again against the new Core. Keep the original
    # binary/PDB pair only when all IL, metadata and resources outside build IDs match.
    data = bytearray(dll.read_bytes())
    def word(pos): return struct.unpack_from("<H", data, pos)[0]
    def dword(pos): return struct.unpack_from("<I", data, pos)[0]
    pe = dword(0x3c)
    require(data[pe:pe + 4] == b"PE\0\0", "Invalid Memory dependency image.")
    optional = pe + 24
    require(word(optional) in (0x10b, 0x20b), "Invalid optional PE header.")
    directories = optional + (96 if word(optional) == 0x10b else 112)
    sections = optional + word(pe + 20)
    def rva_bytes(rva):
        for i in range(word(pe + 6)):
            s = sections + i * 40
            start = dword(s + 12)
            if start <= rva < start + dword(s + 16):
                return rva - start + dword(s + 20)
        raise ValueError("Invalid PE section address.")
    cli = rva_bytes(dword(directories + 14 * 8))
    guid, size = metadata_stream(data, rva_bytes(dword(cli + 8)), b"#GUID")
    require(size == 16, "Expected one Memory module GUID.")
    data[guid:guid + 16] = bytes(16)
    data[pe + 8:pe + 12] = bytes(4)
    table = rva_bytes(dword(directories + 6 * 8))
    records = dword(directories + 6 * 8 + 4)
    pdb = dll.with_suffix(".pdb").read_bytes()
    pdb_start, _ = metadata_stream(pdb, 0, b"#Pdb")
    codeview = checksum = False
    for pos in range(table, table + records, 28):
        kind, length, _, payload = struct.unpack_from("<IIII", data, pos + 12)
        if kind == 2:
            require(data[payload:payload + 4] == b"RSDS" and
                    data[payload + 4:payload + 20] + data[pos + 4:pos + 8] == pdb[pdb_start:pdb_start + 20],
                    "Memory DLL and portable PDB are not a matching pair.")
            data[payload + 4:payload + 20] = bytes(16)
            data[pos + 4:pos + 8] = bytes(4)
            codeview = True
        elif kind == 19:
            require(length == 39 and data[payload:payload + 7] == b"SHA256\0", "Unexpected PDB checksum.")
            data[payload + 7:payload + 39] = bytes(32)
            checksum = True
    require(codeview and checksum, "Missing Memory build identifiers.")
    return data


def sources(tree):
    for directory, subdirs, names in os.walk(tree):
        subdirs[:] = sorted(d for d in subdirs if d not in ("bin", "obj"))
        for name in sorted(names):
            yield Path(directory) / name


def inputs():
    result = {f: sha(ROOT / f) for f in ("Directory.Build.props", "global.json")}
    for folder in ("TrainerStudio.Core", "TrainerStudio.App", "TrainerStudio.MakerHost", "TrainerStudio.Memory", "Shared"):
        for p in sources(ROOT / "src" / folder):
            if p.suffix.lower() in (".cs", ".csproj", ".xaml", ".manifest", ".resx"):
                result[p.relative_to(ROOT).as_posix()] = sha(p)
    return result


def prepare(package, stage):
    require(not (stage / "manifest.json").exists() and not any((stage / "ready").glob("*")), "Use a fresh stage.")
    stage.mkdir(parents=True, exist_ok=True)
    ready = stage / "ready"
    ready.mkdir(exist_ok=True)
    source_inputs = inputs()
    entries, dependencies = {}, {}

    def add(relative, source):
        relative = Path(relative).as_posix()
        dst = contained(package, relative)
        old = sha(dst) if dst.exists() else None
        new = sha(source)
        require(relative not in entries or entries[relative]["new"] == new, f"Conflicting replacements: {relative}")
        entries[relative] = dict(source=source.relative_to(stage).as_posix(), old=old, new=new)

    for location, project, assembly, destination in PROJECTS:
        build = stage / "publish" / location
        subprocess.run(["dotnet", "publish", str(ROOT / "src" / project / (project + ".csproj")),
                        "-r", "win-x64", "-c", "Release", "--self-contained", "true", "-p:PublishSingleFile=false",
                        "-v:q", "-o", str(build)], check=True)
        binaries = {s + ext for s in (assembly, CORE) for ext in (".dll", ".pdb")}
        memory = build / "TrainerStudio.Memory.dll"
        if memory.exists():
            require(memory_image(memory) == memory_image(contained(package, (Path(destination) / memory.name).as_posix())),
                    "Published Memory dependency has changed IL, CLR metadata or resources; use a full package publish.")
        for p in sources(build):
            relative = (Path(destination) / p.relative_to(build)).as_posix()
            if p.parent == build and p.name in binaries:
                add(relative, p)
            else:
                old = contained(package, relative)
                same_memory_library = p.parent == build and p.name in ("TrainerStudio.Memory.dll", "TrainerStudio.Memory.pdb") and memory.exists()
                require(old.is_file() and (same_memory_library or sha(old) == sha(p)), f"Publish dependency differs; use a full package publish: {relative}")
                dependencies[relative] = sha(old)

    core = stage / "publish/app" / (CORE + ".dll")
    symbols = core.with_suffix(".pdb")
    core_before = sha(package / core.name)
    pdb_before = sha(package / symbols.name)
    core_files = sorted(package.rglob(core.name))
    require(len(core_files) >= 16, "Expected both Maker/Launcher worker layouts in the package.")
    for dll in core_files:
        relative = dll.relative_to(package)
        require(sha(contained(package, relative)) == core_before, f"Core baseline differs: {relative}")
        add(relative, core)
        pdb = dll.with_suffix(".pdb")
        if pdb.exists():
            require(sha(pdb) == pdb_before, f"Symbol baseline differs: {pdb}")
            add(relative.with_suffix(".pdb"), symbols)

    # Retain the portable bootstrap and its separate PDB. Its job is to extract the
    # player. The templated host and the three templated workers each load our Core.
    template_rel = PORTABLE + "/template.json"
    archive_rel = PORTABLE + "/player-runtime.zip"
    baseline = contained(package, archive_rel)
    template = json.loads(contained(package, template_rel).read_text(encoding="utf-8-sig"))
    require(template["schemaVersion"] == 1 and template["runtimeSha256"].lower() == sha(baseline)
            and template["stubSha256"].lower() == sha(contained(package, PORTABLE + "/PortableLauncher.exe")),
            "Current portable template hash mismatch.")
    replace = {folder + "/" + core.name: core for folder in PLAYERS}
    archive = ready / "player-runtime.zip"
    with zipfile.ZipFile(baseline) as original, zipfile.ZipFile(archive, "x") as output:
        names = original.namelist()
        require(len(names) == len(set(names)) and set(replace) == {n for n in names if n.endswith("/" + core.name)},
                "Unexpected portable Core layout or duplicate entry.")
        output.comment = original.comment
        for item in original.infolist():
            source = replace.get(item.filename)
            if source:
                with original.open(item) as old:
                    require(digest(old) == core_before, f"Portable Core baseline differs: {item.filename}")
            with (source.open("rb") if source else original.open(item)) as content, output.open(copy.copy(item), "w") as target:
                shutil.copyfileobj(content, target, 1024 * 1024)
    with zipfile.ZipFile(baseline) as old, zipfile.ZipFile(archive) as new:
        require(old.namelist() == new.namelist(), "Portable entry inventory changed.")
        for n in old.namelist():
            with old.open(n) as before, new.open(n) as after:
                expected = sha(core) if n in replace else digest(before)
                require(digest(after) == expected, f"Portable entry failed verification: {n}")
    for folder in PLAYERS:
        relative = f"{PORTABLE}/symbols/runtime/{folder}/{CORE}.pdb"
        require(sha(contained(package, relative)) == pdb_before, f"Unexpected portable symbols: {relative}")
        add(relative, symbols)
    add(archive_rel, archive)
    template["runtimeSha256"] = sha(archive).upper()
    save(ready / "template.json", template)
    add(template_rel, ready / "template.json")

    for folder in SNAPSHOTS:
        for p in sources(ROOT / "src" / folder):
            if p.suffix not in (".cs", ".csproj"):
                continue
            rel = p.relative_to(ROOT / "src")
            relative = (Path(PORTABLE) / "symbols/source" / rel).as_posix()
            installed = contained(package, relative)
            if installed.exists() and sha(installed) == sha(p):
                continue
            snapshot = ready / "source" / rel
            snapshot.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(p, snapshot)
            add(relative, snapshot)
    require(source_inputs == inputs(), "Source changed during staging. Prepare a new stage.")
    save(stage / "manifest.json", dict(version=1, package=str(package), sources=source_inputs, dependencies=dependencies,
                                       files=entries, portableCores=sorted(replace), portableEntries=len(names)))
    print(f"Prepared {len(entries)} verified files and {len(names)} portable entries; {stage}", flush=True)


def verify(package, stage, installed=False):
    manifest = json.loads((stage / "manifest.json").read_text(encoding="utf-8"))
    require(manifest["version"] == 1 and Path(manifest["package"]) == package, "Stage targets a different package.")
    require(manifest["sources"] == inputs(), "Source changed since staging.")
    for relative, expected in manifest["dependencies"].items():
        require(sha(contained(package, relative)) == expected, f"Dependency changed: {relative}")
    for relative, item in manifest["files"].items():
        require(sha(contained(stage, item["source"])) == item["new"], f"Staged file changed: {relative}")
        target = contained(package, relative)
        actual = sha(target) if target.exists() else None
        require(actual == item["new" if installed else "old"], f"Target hash mismatch: {relative}")
    return manifest


def replace(source, target):
    target.parent.mkdir(parents=True, exist_ok=True)
    temporary = target.with_name("." + target.name + "." + uuid.uuid4().hex + ".tmp")
    try:
        with temporary.open("xb") as output, source.open("rb") as data:
            shutil.copyfileobj(data, output, 1024 * 1024)
        os.replace(temporary, target)
    finally:
        if temporary.exists():
            temporary.unlink()


def apply(package, stage):
    manifest = verify(package, stage)
    env = {**os.environ, "TRAINER_UPDATE_PACKAGE": str(package) + os.sep}
    check = "$busy = @(Get-Process | Where-Object { $_.Path -and $_.Path.StartsWith($env:TRAINER_UPDATE_PACKAGE, [StringComparison]::OrdinalIgnoreCase) }); if($busy){ $busy | Select-Object Name,Id; exit 1 }"
    subprocess.run(["pwsh", "-NoProfile", "-Command", check], env=env, check=True)
    backup = stage / ("backup-" + uuid.uuid4().hex)
    backup.mkdir()
    changed = {k: v for k, v in manifest["files"].items() if v["old"] != v["new"]}
    for relative, item in changed.items():
        if item["old"] is not None:
            saved = contained(backup, relative)
            saved.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(contained(package, relative), saved)
            require(sha(saved) == item["old"], f"Backup failed: {relative}")
    applied = []
    try:
        for relative, item in changed.items():
            target = contained(package, relative)
            require((sha(target) if target.exists() else None) == item["old"], f"Target changed during apply: {relative}")
            replace(contained(stage, item["source"]), target)
            applied.append(relative)
        verify(package, stage, installed=True)
    except BaseException:
        for relative in reversed(applied):
            target = contained(package, relative)
            if changed[relative]["old"] is None:
                target.unlink()
            else:
                replace(contained(backup, relative), target)
        raise
    save(backup / "applied.json", dict(files=applied, manifestSha256=sha(stage / "manifest.json")))
    print(f"Verified {len(applied)} installed changes. Backups: {backup}", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("prepare", "verify", "apply", "verify-installed"))
    parser.add_argument("stage", type=Path)
    parser.add_argument("--package", type=Path, default=ROOT / "artifacts/current")
    args = parser.parse_args()
    package, stage = args.package.resolve(), args.stage.resolve()
    require(os.name == "nt" and package.is_dir(), "This updater requires the complete Windows package.")
    require(not stage.is_relative_to(package) and not package.is_relative_to(stage), "Stage and package must be separate.")
    if args.action == "prepare":
        prepare(package, stage)
    elif args.action == "apply":
        apply(package, stage)
    else:
        verify(package, stage, installed=args.action == "verify-installed")
        print(f"Verified {args.action}: {stage}")
