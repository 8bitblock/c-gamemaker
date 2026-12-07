"""Run the HUSTLE prediction fixture with the matched stock methods in standalone Godot.

The installed pack is read only. Retained token streams run in a temporary
project containing an inert Game scene and no Steam or game native libraries.
"""

import argparse
import hashlib
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile


PACK_SHA = "9466f7e4fefb3232ce99847df2d096e28dc14dcaf963ea9b111b935516bbf566"
MAIN_LINES = [(1, 4), (11, 29), (37, 38), (192, 195), (660, 665), (701, 718),
              (755, 757), (767, 814), (816, 854), (859, 866)]
PANEL_LINES = [(1, 1), (5, 9), (16, 41), (46, 46), (51, 53), (104, 105), (160, 160),
               (172, 174), (376, 393), (395, 443), (511, 521), (589, 589), (692, 692)]
BUTTONS = ("ActionButton", "ContinueButton")


def pack_members(path):
    data = path.read_bytes()
    if hashlib.sha256(data).hexdigest() != PACK_SHA:
        raise ValueError("Use the stock HUSTLE pack for Steam build 23959498.")
    count, = struct.unpack_from("<I", data, 84)
    pos = 88
    wanted = {"res://main.gdc", "res://ui/ActionSelector/ActionButtons.gdc"}
    wanted.update(f"res://ui/ActionSelector/{name}.gdc" for name in BUTTONS)
    members = {}
    for _ in range(count):
        length, = struct.unpack_from("<I", data, pos)
        pos += 4
        name = data[pos:pos + length].decode().rstrip("\0")
        pos += length
        offset, size = struct.unpack_from("<QQ", data, pos)
        pos += 32  # Includes the member MD5.
        if name in wanted:
            members[name] = data[offset:offset + size]
    if set(members) != wanted:
        raise ValueError("The pack is missing one of the stock prediction scripts.")
    return members


def token_lines(raw):
    version, names, constants, line_count, count = struct.unpack_from("<5I", raw, 4)
    if raw[:4] != b"GDSC" or version != 13:
        raise ValueError("Unsupported Godot compiled script format.")
    # Version 13 stores variable-length identifier/constants tables before
    # pairs (token index, source line). Tokens occupy one or four bytes.
    # Locate the exact line table, retaining the original tables byte for byte.
    low = max(24 + 8 * line_count, len(raw) - 4 * count)
    for token_start in range((low + 3) & ~3, len(raw) - count + 1, 4):
        start = token_start - line_count * 8
        if struct.unpack_from("<II", raw, start) != (0, 1):
            continue
        mapping = dict(struct.iter_unpack("<II", raw[start:token_start]))
        if len(mapping) != line_count or max(mapping) >= count:
            continue
        rows = {}
        line = 1
        pos = token_start
        for index in range(count):
            if pos >= len(raw):
                break
            line = mapping.get(index, line)
            length = 4 if raw[pos] & 128 else 1
            rows.setdefault(line, []).append(raw[pos:pos + length])
            pos += length
        if pos == len(raw) and rows[max(rows)][-1] == b"\x60":
            return (version, names, constants), raw[24:start], rows
    raise ValueError("Could not read the token/line map.")


def excerpt(raw, ranges, panel=False):
    header, tables, rows = token_lines(raw)
    chosen = []
    for n, tokens in rows.items():
        if not any(left <= n <= right for left, right in ranges):
            continue
        if panel and n in (18, 19):
            # Drop only Fighter/PlayerExtra type annotations on fixture fields.
            tokens = tokens[:3]
        chosen.append((n, tokens))
        if panel and n in (589, 692):
            # Buttons refresh their graphical state after action_clicked. No
            # button widgets are present; only these two UI bodies are stubs.
            chosen.append((n + 1, [struct.pack("<I", 89 | 128 | (1 << 8)), bytes([45])]))
    chosen.append((max(n for n, _ in chosen) + 1, [bytes([96])]))
    cursor = 0
    line_map = bytearray()
    stream = bytearray()
    for n, tokens in chosen:
        line_map.extend(struct.pack("<II", cursor, n))
        stream.extend(b"".join(tokens))
        cursor += len(tokens)
    return b"GDSC" + struct.pack("<5I", *header, len(chosen), cursor) + tables + line_map + stream


def run(engine, pack):
    if not engine.is_file() or not engine.name.lower().startswith("godot"):
        raise ValueError("Supply the standalone Godot 3.5.1 executable.")
    fixture = Path(__file__).resolve().parent
    source = Path(os.environ.get("YOMI_TEST_SOURCE", fixture.parents[1] / "trainers/YomiHustle/Portable")).resolve()
    members = pack_members(pack)
    with tempfile.TemporaryDirectory(prefix="hustle-ghost-") as temporary:
        project = Path(temporary)
        for name in ("LockedPrediction.gd", "Game.tscn", "PredictionGhost.gd", "PredictionWidgets.gd"):
            shutil.copy2(fixture / name, project / name)
        shutil.copy2(fixture / "PredictionStockPanel.gd.in", project / "StockPanelWrapper.gd")
        for key, dest, ranges in [("res://main.gdc", "StockMain.gdc", MAIN_LINES),
                                  ("res://ui/ActionSelector/ActionButtons.gdc", "StockPanel.gdc", PANEL_LINES)]:
            original = members[key]
            code = excerpt(original, ranges, dest == "StockPanel.gdc")
            (project / dest).write_bytes(code)
            print(f"{key} {hashlib.sha256(original).hexdigest()} -> {dest} {hashlib.sha256(code).hexdigest()}")
        for name in BUTTONS:
            # Both widgets are self-contained. Run their original methods,
            # including the special color handling for the Hold button.
            (project / f"{name}.gdc").write_bytes(members[f"res://ui/ActionSelector/{name}.gdc"])
        (project / "project.godot").write_text(
            'config_version=4\n[application]\nconfig/name="InertStockGhostTest"\n'
            '[autoload]\nGlobal="*res://Global.gd"\nReplayManager="*res://Replay.gd"\n'
            '[display]\nwindow/size/width=80\nwindow/size/height=80\n'
            '[rendering]\nquality/driver/driver_name="GLES2"\n[logging]\nfile_logging/enable_file_logging=false\n',
            encoding="utf8")
        (project / "Global.gd").write_text("extends Node\nvar current_game\nvar freeze_ghost_sound=false\n", encoding="utf8")
        (project / "Replay.gd").write_text("extends Node\nvar playback=false\nvar replaying_ingame=false\n"
                                           "var resimulating=false\nvar play_full=false\n", encoding="utf8")
        env = dict(os.environ, YOMI_TEST_SOURCE=source.as_posix(), YOMI_TEST_STOCK_PREDICTION="res://StockMain.gdc",
                   YOMI_TEST_STOCK_PANEL="res://StockPanelWrapper.gd")
        for key in ("APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_CONFIG_HOME"):
            directory = project / key
            directory.mkdir()
            env[key] = str(directory)
        startup = None
        if os.name == "nt":
            startup = subprocess.STARTUPINFO()
            startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
            startup.wShowWindow = subprocess.SW_HIDE
        proc = subprocess.run([str(engine), "--no-window", "--audio-driver", "Dummy", "--path", str(project),
                               "--script", "res://LockedPrediction.gd"], env=env, cwd=project, startupinfo=startup,
                              stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=25)
        text = proc.stdout.decode("utf8", errors="replace")
        print(text)
        if proc.returncode != 0 or "SCRIPT ERROR" in text or "checks, 0 failures" not in text:
            raise SystemExit(1)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--engine", type=Path, required=True)
    parser.add_argument("--pack", type=Path, required=True)
    args = parser.parse_args()
    run(args.engine.resolve(), args.pack.resolve())
