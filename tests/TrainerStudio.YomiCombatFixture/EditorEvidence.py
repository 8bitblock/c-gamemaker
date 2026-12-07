"""Produce a portable evidence file from a completed published editor run."""
import argparse
import hashlib
import json
import zipfile
from pathlib import Path


def read(path):
    return json.loads(path.read_bytes())


def lines(path):
    return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines() if line.strip()]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--earlier-ui", type=Path, help="Earlier independent window gestures from the same test campaign")
    parser.add_argument("--in-flight", type=Path, help="Qualified released-while-flying projectile receipt")
    args = parser.parse_args()
    run = args.run.resolve()
    publication = read(run / "publication.json")
    archive = run / "tested-project.trainer.zip"
    assert hashlib.sha256(archive.read_bytes()).hexdigest() == publication["archiveSha256"], "This run used a different publication."
    with zipfile.ZipFile(archive) as package:
        original = json.loads(package.read("project.json").decode("utf-8-sig"))["profile"]
        original_action = next(c for c in original["controls"] if c["name"] == publication["actionName"])
        assert hashlib.sha256(original_action["script"].encode("utf-8")).hexdigest() == publication["actionSha256"]
    target = read(run / "target.json")
    launches = lines(run / "action-receipts.jsonl")
    assert launches and all(e["status"]["state"] == "completed" and e["processId"] == target["processId"] for e in launches)
    records = lines(run / "combat-trials.jsonl")
    trials = []
    follows = []
    updates = []
    responses = []
    projectiles = []
    for entry in records:
        if "physicalEditorObserved" in entry:
            updates.append({"utc":entry["utc"], **entry["physicalEditorObserved"]})
        elif "projectileTrial" in entry:
            old, new = entry["before"], entry["after"]
            projectiles.append({"case":entry["projectileTrial"],"utc":entry["utc"],"gameId":new["gameId"],"seed":old["seed"],
                "fighterSeeds":old["fighterSeeds"],"positions":[old["p1"],old["p2"]],"nativeBoxesOnFighterMove":old["projectileFighterBoxes"],
                "actors":new["projectiles"],"contacts":new["contacts"],"hpChanges":new["hpChanges"],"damage":new["damage"]})
        elif entry.get("check") == "Automatic current-move selection":
            follows.append({"utc":entry["utc"], "gameId":entry["before"]["gameId"],
                            "before":entry["before"]["move"], "after":entry["after"]["move"],
                            "selectedStockAction":entry["observedAfter"]["selected"], "activeStockState":entry["observedAfter"]["move"]})
        elif "check" in entry:
            a, b = entry["before"], entry["after"]
            trials.append({"name":entry["check"],"utc":entry["utc"],"matchId":a["gameId"],"matchSeed":a["seed"],
                           "fighterSeeds":a["fighterSeeds"],"positions":[a["p1"],a["p2"]],"hpBefore":a["hp"],"hpAfter":b["hp"],
                           "hurtbox":a["hurtbox"],"hurtboxResetSource":a["defaultHurtbox"],"attackHitbox":a["hitbox"],
                           "start":a["start"],"duration":a["duration"],"cachedStartFrames":a["activationIndex"],"earliest":a["earliest"],
                           "activeMoveFrames":b["activeFrames"],"contacts":b["contacts"],"hpChanges":b["hpChanges"],"damage":b["damage"]})
        elif "transport" in entry:
            r = entry["response"]
            receipt = {"utc":entry["utc"],"request":entry["request"]}
            if "error" in r: receipt["error"]=r["error"]
            else:
                v = r["result"]
                receipt["readback"] = {k:v[k] for k in ("gameId","seat","move","moveLabel","selectedMove","box") if k in v}
                receipt["readback"]["hurtbox"]={k:s for k,s in v.get("hurtbox",{}).items() if k in ("x","y","width","height","enabled","configured","values","original")}
                receipt["readback"]["boxes"]=[{k:s for k,s in box.items() if k in ("name","x","y","width","height","start","duration","attackEnabled","timingEnabled","attackConfigured","timingConfigured","attackValues","timingValues","projectile","projectileScene","projectileState")} for box in v.get("boxes",[])]
            responses.append(receipt)
    expected=[35,0,0,35,0,35,35,0,35,35]
    assert [r["damage"] for r in trials[-10:]] == expected and follows
    assert [r["contacts"][0]["tick"] if r["contacts"] else None for r in trials[-10:]] == [4,None,None,4,None,4,4,None,8,4]
    evidence = {
        "scope": "Local stock Ninja vs Cowboy for melee. Projectile cases, when present, use Ninja vs Ninja. Maker imported and published the editable project against an isolated byte-identical Steam copy. Launcher started and attached to that game and opened its editor. Automated edits used the published YomiClient and registered companion. Time-stamped native window observations come from the running game.",
        "observation": "A test autoload in the private copy chose stock fighters, fixed initial positions and RNG, submitted their normal moves and advanced the game. It recorded stock hitbox/hurtbox nodes, cached activation frames, hit_something contact signals and HP. It did not set combat geometry, timing or HP.",
        "package":{"originalTrainerId":original["id"],"originalControlId":original_action["id"],
                   **{k:publication[k] for k in ("id","actionId","actionName","actionSha256","archiveSha256","companionSha256","clientSha256")}},
        "process":{"gamePid":target["processId"],"startTimeUtcTicks":target["startTimeUtcTicks"],"gameFiles":read(run / "game-sha256.json")},
        "launcherActivations":[{"utc":e["utc"],"seat":e["request"]["inputs"],"status":e["status"],
                                "messages":[v["data"]["message"] for v in e["events"] if v["name"]=="launcher.scriptLog"]} for e in launches],
        "productionTransport":responses,"collisionAndTimingTrials":trials,"automaticMoveFollow":follows,"nativeEditorObservedChanges":updates,
        "projectileTrials":projectiles,
        "reproduction": "From the repository root on Windows, run python tests/TrainerStudio.YomiCombatFixture/RunPublishedEditor.py <new scratch directory> --gesture artifacts/trainer-validation-20261113/yomi-shuriken-canvas.json. The paired in-flight test uses a native canvas recording from this exact published archive. Use --game for a secondary Steam library and --keep-open to leave a fresh match ready for native window gestures."
    }
    if args.earlier_ui:
        earlier = read(args.earlier_ui)
        evidence["earlierNativeWindow"] = {key:earlier[key] for key in ("package","process","nativeEditorObservedChanges")}
        evidence["earlierNativeWindow"]["finalPresetReadbacks"] = earlier["productionTransport"][-2:]
    if args.in_flight:
        flight = read(args.in_flight)
        assert flight["passed"] and flight["trainer"]["archiveSha256"] == publication["archiveSha256"]
        assert [row["damage"] for row in flight["cases"]] == [0, 60]
        proof = flight["cases"][1]
        evidence["shurikenInFlight"] = {"evidence":args.in_flight.name,
            "sha256":hashlib.sha256(args.in_flight.read_bytes()).hexdigest(),"gamePid":flight["game"]["processId"],
            "canvasTranslation":flight["gesture"]["committedShape"], "holdDamage":flight["cases"][0]["damage"],
            "releaseAt":proof["atSameTickAfterRequest"],"contacts":proof["contactSignals"],"hpChanges":proof["hpChanges"],"releaseDamage":proof["damage"]}
    args.output.write_text(json.dumps(evidence,indent=2)+"\n",encoding="utf-8")
    print(f"Saved {len(trials)} collision cases, {len(responses)} companion receipts, {len(updates)} observed editor states.")


if __name__ == "__main__":
    main()
