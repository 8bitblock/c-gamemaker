"""Assert combat outcomes by driving the published editor and observing stock matches."""
import argparse
import datetime
import json
import os
import subprocess
import time
from pathlib import Path


def now():
    return datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="milliseconds")


class Trial:
    def __init__(self, folder):
        self.folder = folder.resolve()
        self.evidence = self.folder / "combat-trials.jsonl"
        self.helpers = Path(__file__).resolve().parent
        self.transport = None
        self.sequence = max((int(p.stem.split("-")[-1]) for p in self.folder.glob("reply-*.json")), default=0)

    def note(self, **data):
        with self.evidence.open("a", encoding="utf-8") as writer:
            writer.write(json.dumps(dict(utc=now(), **data)) + "\n")

    def stock(self, op, **args):
        self.sequence += 1
        command = {"id": self.sequence, "op": op, **args}
        pending = self.folder / "pending.json"
        pending.write_text(json.dumps(command), encoding="utf-8")
        # Godot's File.READ briefly denies rename on Windows while polling.
        rename_deadline = time.monotonic() + 3
        while True:
            try:
                os.replace(pending, self.folder / "command.json")
                break
            except PermissionError:
                if time.monotonic() >= rename_deadline:
                    raise
                time.sleep(.015)
        reply = self.folder / f"reply-{self.sequence}.json"
        deadline = time.monotonic() + 35
        while not reply.exists() and time.monotonic() < deadline:
            time.sleep(.035)
        if not reply.exists():
            raise TimeoutError(f"Stock game did not answer {command}.")
        r = json.loads(reply.read_bytes())
        if "error" in r:
            raise RuntimeError(r["error"])
        return r

    def editor(self, op, seat=1, **args):
        if not self.transport:
            dll = self.helpers / "EditorTransport/bin/Release/net10.0-windows/EditorTransport.dll"
            self.transport = subprocess.Popen(["dotnet", str(dll), str(self.folder)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                              text=True, encoding="utf-8", creationflags=subprocess.CREATE_NO_WINDOW)
        req = {"op": op, "seat": seat, **args}
        self.transport.stdin.write(json.dumps(req) + "\n")
        self.transport.stdin.flush()
        line = self.transport.stdout.readline()
        if not line: raise RuntimeError(f"Published client exited with status {self.transport.poll()}.")
        reply = json.loads(line)
        summary = dict(reply)
        if isinstance(reply.get("result"), dict):
            v = reply["result"]
            summary = {"result": {k: v[k] for k in ("seat", "fighter", "gameId", "tick", "move", "selectedMove", "box", "boxes", "hurtbox", "preview") if k in v}}
            if isinstance(v.get("moveLabels"), dict):
                summary["result"]["moveLabel"] = v["moveLabels"].get(v.get("move", ""))
        self.note(transport="Published YomiClient.CombatAsync", request=req, response=summary)
        if "error" in reply:
            raise RuntimeError(f"{req} -> {reply['error']}")
        return reply["result"]

    def close(self):
        if self.transport:
            self.transport.stdin.close()
            self.transport.wait(timeout=12)

    def strike(self, label, prepared):
        result = self.stock("strike", count=15)
        self.note(check=label, before=prepared, after=result)
        assert prepared["seed"] == 17391 and result["seed"] == 17391
        assert result["tick"] == 15 and result["hp"] + result["damage"] == prepared["hp"] == 1500
        assert result["damage"] in (0, 35)
        if result["damage"]:
            assert len(result["contacts"]) == len(result["hpChanges"]) == 1
            assert result["contacts"][0]["tick"] == result["hpChanges"][0]["tick"]
        else:
            assert result["contacts"] == [] and result["hpChanges"] == []
        return result

    def baseline(self):
        for distance, expected in [(10, 35), (40, 0)]:
            fresh = self.stock("match", distance=distance)
            result = self.strike(f"stock at {-distance} and {distance}", fresh)
            assert result["damage"] == expected and result["activeFrames"] == [4, 5], result
            if expected: assert result["contacts"][0]["tick"] == 4
            print(f"Stock half-distance {distance}: {result['damage']} damage, active frames {result['activeFrames']}", flush=True)

    def outcome(self, kind, seat, distance, changes, expected_damage, expected_tick):
        label = f"{kind} at {-distance} and {distance}"
        for enabled in (True, False):
            fresh = self.stock("match", distance=distance)
            selected = {"move": "GroundedPunch" if seat == 1 else "", "box": 0}
            current = self.editor("inspect", seat, **selected)
            assert current["gameId"] == fresh["gameId"]
            identity = dict(selected, gameId=current["gameId"], token=current["token"], expectedMove=current["move"])
            self.editor("set", seat, kind=kind, enabled=True, **identity, **changes)
            if not enabled:
                self.editor("toggle", seat, kind=kind, enabled=False, **identity)
            observed = self.stock("read")
            if kind in ("attack", "hurtbox"):
                key = "hitbox" if kind == "attack" else "hurtbox"
                assert observed[key] == (changes if enabled else fresh[key]), (kind, enabled, observed[key], changes)
                if kind == "hurtbox": assert observed["defaultHurtbox"] == observed[key]
            else:
                start = changes["start"] if enabled else fresh["start"]
                duration = changes["duration"] if enabled else fresh["duration"]
                assert observed["start"] == start and observed["duration"] == duration and observed["activationIndex"] == [start]
                assert observed["earliest"] == start
            result = self.strike(f"{label}, toggle {'on' if enabled else 'off'}", observed)
            expected = expected_damage if enabled else (35 if distance == 10 else 0)
            assert result["damage"] == expected, (kind, enabled, result)
            if expected:
                assert result["contacts"][0]["tick"] == (expected_tick if enabled else 4)
            active = list(range(observed["start"], observed["start"] + observed["duration"]))
            assert result["activeFrames"] == active, (active, result)
            print(f"{kind} {'on' if enabled else 'off'} at {distance}: {result['damage']} damage, contact {result['contacts']}", flush=True)
        self.editor("restoreAll")

    def controls(self):
        self.baseline()
        self.outcome("hurtbox", 2, 10, {"x": 0, "y": -200, "width": 1, "height": 1}, 0, None)
        self.outcome("attack", 1, 10, {"x": 0, "y": -200, "width": 1, "height": 1}, 0, None)
        # The long-range stock punch misses. Extending only this strike reaches the far defender.
        self.outcome("attack", 1, 40, {"x": 40, "y": -12, "width": 64, "height": 14}, 35, 4)
        self.outcome("timing", 1, 10, {"start": 8, "duration": 3}, 35, 8)

    def follow(self):
        opening = self.stock("match", distance=10)
        before = self.editor("inspect", 1, move="")
        entered = self.stock("hover")
        after = self.editor("inspect", 1, move="")
        assert before["gameId"] == after["gameId"] == opening["gameId"]
        assert after["move"] == entered["selected"] == "GroundedPunch"
        assert before["move"] != after["move"] and before["selectedMove"] == before["move"] and after["selectedMove"] == after["move"]
        self.note(check="Automatic current-move selection", observedBefore=opening, observedAfter=entered, before=before, after=after)
        print(f"Follow moved from {before['move']} to {after['move']}", flush=True)

    def projectile(self):
        normal = {"x": 0, "y": 0, "width": 6, "height": 6}
        displaced = {"x": 0, "y": -200, "width": 1, "height": 1}
        for mode in ("stock", "on", "off"):
            fresh = self.stock("match", distance=55, projectile=True)
            assert fresh["seed"] == 1932 and fresh["projectileFighterBoxes"] == 0
            before = self.editor("inspect", 1, move="Fireball", box=0)
            box = before["boxes"][0]
            assert box["projectile"] and box["projectileState"] == "Default"
            assert box["projectileScene"].endswith("/StickmanFireball.tscn") and box["original"] == dict(normal, start=1, duration=5)
            target = dict(move="Fireball", box=0, gameId=before["gameId"], expectedMove="Fireball", token=before["token"], kind="attack")
            if mode != "stock":
                self.editor("set", 1, enabled=True, **target, **displaced)
            if mode == "off":
                self.editor("toggle", 1, enabled=False, **target)
            opponent = self.editor("inspect", 2, move="Fireball")
            assert all(opponent["boxes"][0][k] == v for k,v in normal.items())
            result = self.stock("cast", count=35)
            actor = result["projectiles"][0]
            expected = 0 if mode == "on" else 60
            assert actor["tick"] == 9 and actor["record"]["seat"] == 1
            assert actor["record"]["shape"] == (displaced if mode == "on" else normal)
            assert result["damage"] == expected and result["hp"] == fresh["hp"] - expected
            assert [r["tick"] for r in result["hpChanges"]] == ([] if mode == "on" else [16])
            assert [r["tick"] for r in result["contacts"]] == ([] if mode == "on" else [16])
            self.note(projectileTrial=mode, before=fresh, after=result)
            print(f"Shuriken {mode}: spawn {actor['tick']}, {expected} damage; HP changes {result['hpChanges']}", flush=True)

    def capture_ui(self):
        result = self.stock("read")
        observed = {k: result[k] for k in ("gameId", "tick", "move", "selected", "hp", "hitbox", "p1Hurtbox", "p1DefaultHurtbox",
                                            "hurtbox", "defaultHurtbox", "start", "duration", "activationIndex", "earliest", "projectiles")}
        self.note(physicalEditorObserved=observed)
        print(json.dumps(observed), flush=True)

    def observe_ui(self):
        # Read-only while the user operates the native editor. Only log distinct
        # stock collision values so the times can be reconciled with each gesture.
        last = None
        stop = self.folder / "end-ui-observation"
        deadline = time.monotonic() + 1800
        while not stop.exists() and time.monotonic() < deadline:
            result = self.stock("read")
            observed = {k: result[k] for k in ("gameId", "tick", "move", "selected", "hp", "hitbox", "p1Hurtbox", "p1DefaultHurtbox",
                                                "hurtbox", "defaultHurtbox", "start", "duration", "activationIndex", "earliest")}
            if observed != last:
                self.note(physicalEditorObserved=observed)
                print(json.dumps(observed), flush=True)
                last = observed
            time.sleep(.28)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    parser.add_argument("operation", choices=("stock", "editor", "baseline", "controls", "follow", "projectile", "capture_ui", "observe_ui"))
    parser.add_argument("request", nargs="?")
    args = parser.parse_args()
    t = Trial(args.run)
    try:
        if args.operation in ("stock", "editor"):
            req = json.loads(args.request or "{}")
            print(json.dumps(getattr(t, args.operation)(**req)))
        else:
            getattr(t, args.operation)()
    finally:
        t.close()


if __name__ == "__main__":
    main()
