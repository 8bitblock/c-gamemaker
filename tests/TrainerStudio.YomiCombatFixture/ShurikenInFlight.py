"""Apply a captured native canvas translation, then test a held and an in-flight release."""
import argparse
import hashlib
import json
from pathlib import Path

from EditorTrials import Trial, now


def digest(path):
    with path.open("rb") as data:
        return hashlib.file_digest(data, "sha256").hexdigest()


def run_cast(trial, shape, release):
    fresh = trial.stock("match", distance=55, projectile=True)
    assert fresh["tick"] == 0 and fresh["seed"] == 1932 and fresh["fighterSeeds"] == [1932, 1933]
    assert fresh["hp"] == 1500 and fresh["p1"] == {"x":-55,"y":0} and fresh["p2"] == {"x":55,"y":0}
    before = trial.editor("inspect", 1, move="Fireball", box=0)
    box = before["boxes"][0]
    assert before["gameId"] == fresh["gameId"] and box["projectileScene"].endswith("StickmanFireball.tscn")
    assert box["original"] == {"x":0,"y":0,"width":6,"height":6,"start":1,"duration":5}
    target = dict(move="Fireball", box=0, gameId=before["gameId"], expectedMove="Fireball", token=before["token"], kind="attack")
    set_request = dict(op="set", seat=1, enabled=True, **target, **shape)
    changed = trial.editor(**set_request)
    assert changed["boxes"][0]["attackEnabled"] and changed["boxes"][0]["attackValues"] == shape
    prior = trial.stock("cast", count=12, manualClock=True)
    assert prior["castSubmissions"] == 1 and prior["tick"] == 12 and prior["damage"] == 0
    motion = prior["projectiles"]
    assert [o["tick"] for o in motion] == [9,10,11,12]
    actor = motion[0]["record"]["instance"]
    box_id = motion[0]["record"]["boxInstance"]
    assert all(e["record"]["instance"] == actor and e["record"]["boxInstance"] == box_id and e["record"]["shape"] == shape for e in motion)
    assert motion[0]["record"]["position"] != motion[-1]["record"]["position"]
    toggle_request = dict(op="toggle",seat=1,enabled=False,**target) if release else None
    if release:
        switched = trial.editor(**toggle_request)
        assert switched["boxes"][0]["attackEnabled"] is False and switched["boxes"][0]["attackValues"] == shape
    during = trial.stock("read")
    current = during["projectiles"][-1]["record"]
    original = {k:box["original"][k] for k in ("x","y","width","height")}
    assert during["gameId"] == fresh["gameId"] and during["tick"] == 12
    assert current["instance"] == actor and current["boxInstance"] == box_id
    assert current["position"] == motion[-1]["record"]["position"] and current["shape"] == (original if release else shape)
    last = trial.stock("advance", count=23, manualClock=True)
    assert last["tick"] == 35 and last["castSubmissions"] == 1 and last["gameId"] == fresh["gameId"]
    assert {(r["record"]["instance"],r["record"]["boxInstance"]) for r in last["projectiles"]} == {(actor,box_id)}
    assert last["hpChanges"] == ([{"tick":16,"hp":1440}] if release else [])
    assert last["damage"] == (60 if release else 0) and last["hp"] == 1500 - last["damage"]
    if release:
        contact, = last["contacts"]
        assert contact["tick"] == 16 and contact["projectileSeat"] == 1 and contact["victimSeat"] == 2
        assert contact["projectileInstance"] == actor and contact["emitterBoxInstance"] == contact["reportedBoxInstance"] == box_id
        assert contact["shapeAtContact"] == original and contact["hp"] == last["hp"]
    else:
        assert last["contacts"] == [] and all(sample["record"]["shape"] == shape for sample in last["projectiles"])
    return {"case":"toggle off in flight" if release else "hold drag through flight", "gameId":fresh["gameId"],
        "fighterSeeds":fresh["fighterSeeds"],"startPositions":[fresh["p1"],fresh["p2"]],"hpBefore":fresh["hp"],"startTick":fresh["tick"],
        "move":before["move"],"visibleMove":before["moveLabels"]["Fireball"],"nativeBox":box["name"],"nativeScene":box["projectileScene"],
        "productionSetRequest":set_request,"productionToggleRequest":toggle_request,"beforeToggleOrControl":motion,"atSameTickAfterRequest":{"tick":during["tick"],**current},
        "finalTick":last["tick"],"castSubmissions":last["castSubmissions"],"actorTrace":last["projectiles"],"contactSignals":last["contacts"],
        "hpChanges":last["hpChanges"],"hpAfter":last["hp"],"damage":last["damage"]}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run",type=Path)
    parser.add_argument("gesture",type=Path,help="JSON evidence from the shipped CombatCanvas mouse handlers")
    parser.add_argument("output",type=Path)
    parser.add_argument("--shape-key",required=True,help="Dotted JSON key for the native handler's x/y/width/height")
    args = parser.parse_args()
    source = json.loads(args.gesture.read_bytes())
    raw = source
    for key in args.shape_key.split("."):
        raw = raw[int(key)] if isinstance(raw,list) else raw[key]
    shape = {key:raw[key] for key in ("x","y","width","height")}
    assert shape["x"] == 0 and shape["y"] <= -45 and shape["width"] == shape["height"] == 6, shape
    run = args.run.resolve()
    publication = json.loads((run / "publication.json").read_bytes())
    target = json.loads((run / "target.json").read_bytes())
    assert source["passed"] and source["commitCount"] == 1 and not source["bodyLayer"]
    assert source["archiveSha256"].lower() == publication["archiveSha256"] and source["companionSha256"].lower() == publication["companionSha256"]
    assert source["original"] == {"x":0,"y":0,"width":6,"height":6}
    assert digest(run / "tested-project.trainer.zip") == publication["archiveSha256"]
    assert digest(Path(publication["companion"])) == publication["companionSha256"] and digest(Path(publication["client"])) == publication["clientSha256"]
    trial = Trial(run)
    try:
        cases = [run_cast(trial,shape,release) for release in (False,True)]
    finally:
        trial.close()
    evidence = {"passed":True,"utc":now(),"trainer":{k:publication[k] for k in ("id","actionId","actionName","actionSha256","archiveSha256","companionSha256","clientSha256")},
        "game":{"processId":target["processId"],"startTimeUtcTicks":target["startTimeUtcTicks"],"files":json.loads((run / "game-sha256.json").read_bytes())},
        "method":"The native canvas supplied the translation. The published client applied the resulting drag geometry and the off checkbox command through its authenticated companion. A stock single-player match submitted one normal Shuriken per trial. The fixture stepped the stock game, briefly suspending its normal process callbacks so a trainer pipe round trip could occur at a fixed tick.",
        "observations":"Each live projectile and its attacking collision box were identified separately. The callback bound directly to that box's hit_something signal records the emitting actor, emitting box, payload-reported box, victim, and tick. Defender HP was observed independently on every simulation step.",
        "gesture":{"file":args.gesture.name,"sha256":digest(args.gesture),"key":args.shape_key,"committedShape":shape,
            "original":source["original"],"handlers":source["handlers"],"commitCount":source["commitCount"],"startPixel":source["startPixel"],"endPixel":source["endPixel"]},
        "scope":"The two independent local matches share the same seed, geometry, fighter positions, and aim. Instance identities are compared within each match. Production trainer operations were sent programmatically. The desktop was not operated in this test.",
        "observer":{"file":"tests/TrainerStudio.YomiCombatFixture/EditorMatch.gd","sha256":digest(Path(__file__).with_name("EditorMatch.gd"))},
        "matchSeed":1932,"command":{"P1":"Fireball","aim":{"x":100,"y":0},"P2":"Wait"},"cases":cases}
    assert cases[0]["gameId"] != cases[1]["gameId"] and cases[0]["startPositions"] == cases[1]["startPositions"]
    args.output.write_text(json.dumps(evidence,indent=2)+"\n",encoding="utf-8")
    for case in cases:
        print(case["case"],case["damage"],case["hpChanges"],case["atSameTickAfterRequest"])


if __name__ == "__main__":
    main()
