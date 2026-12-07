"""Prepare an isolated, byte-identical Steam build for the published combat editor test."""
import argparse
import hashlib
import json
import os
import shutil
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    parser.add_argument("--game", type=Path, default=Path(os.environ["ProgramFiles(x86)"]) / "Steam/steamapps/common/YourOnlyMoveIsHUSTLE")
    args = parser.parse_args()
    run = args.run.resolve()
    run.mkdir(parents=True, exist_ok=True)
    copy = run / "game"
    copy.mkdir(exist_ok=False)
    names = ("YourOnlyMoveIsHUSTLE.exe", "YourOnlyMoveIsHUSTLE.pck", "tbfg.dll", "steam_api64.dll", "vcruntime140.dll")
    digests = {}
    for name in names:
        source = args.game / name
        target = copy / name
        shutil.copyfile(source, target)
        with source.open("rb") as left, target.open("rb") as right:
            digest = hashlib.file_digest(left, "sha256").hexdigest()
            if digest != hashlib.file_digest(right, "sha256").hexdigest():
                raise ValueError(f"Copy of {name} failed verification.")
            digests[name] = digest
    observer = Path(__file__).resolve().with_name("EditorMatch.gd")
    (copy / "override.cfg").write_text("[autoload]\nYomiCombatTrial=" + json.dumps(observer.as_posix()) + "\n", encoding="utf-8")
    roaming = run / "roaming/YourOnlyMoveIsHUSTLE"
    roaming.mkdir(parents=True)
    (roaming / "modded.json").write_text('{"modsEnabled":false}', encoding="utf-8")
    (run / "local/Temp").mkdir(parents=True)
    (run / "game-sha256.json").write_text(json.dumps(digests, indent=2), encoding="utf-8")
    print(run)


if __name__ == "__main__":
    main()
