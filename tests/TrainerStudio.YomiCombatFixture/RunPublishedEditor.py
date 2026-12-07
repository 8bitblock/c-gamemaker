"""Run the published YOMI combat editor against a fresh local stock game on Windows."""
import argparse
import subprocess
import sys
import time
from pathlib import Path

from EditorTrials import Trial


def wait_for_file(path, process):
    deadline = time.monotonic() + 130
    while time.monotonic() < deadline:
        if path.is_file() and path.stat().st_size:
            return
        if process.poll() not in (None, 0):
            raise RuntimeError(f"Launcher failed ({process.returncode}); see the run's launcher log.")
        time.sleep(.1)
    raise TimeoutError(f"Timed out waiting for {path.name}. See the run's launcher log.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=Path, help="New scratch directory for copied game, evidence and a private Maker publication")
    parser.add_argument("--archive", type=Path, help="Editable trainer ZIP (defaults to the production YOMI project)")
    parser.add_argument("--game", type=Path, help="Stock Steam game folder, if Steam uses a secondary library")
    parser.add_argument("--gesture", type=Path, help="Recorded CombatCanvas drag from this exact archive, for the paired in-flight test")
    parser.add_argument("--keep-open", action="store_true", help="Leave a fresh local Shuriken match open for native drag observations")
    args = parser.parse_args()
    fixture = Path(__file__).resolve().parent
    root = fixture.parent.parent
    run = args.run.resolve()
    archive = (args.archive or root / "trainers/YomiHustle/Yomi-Hustle.trainer.zip").resolve()
    if run.exists() and any(run.iterdir()):
        parser.error("Choose an empty run directory to preserve existing records.")
    subprocess.run([sys.executable, fixture / "PrepareEditorRun.py", run, *(["--game", args.game] if args.game else [])], check=True)
    subprocess.run(["dotnet", "build", fixture / "EditorTransport/EditorTransport.csproj", "-c", "Release", "--nologo", "-v:q"], check=True)
    driver = ["node", str(fixture / "EditorLauncher.cjs"), str(run)]
    trial = Trial(run)
    ready = False
    leave_open = False
    try:
        with (run / "launcher.log").open("wb") as log:
            # On Windows the started game can keep the host's stdout handle. Wait
            # for authenticated attach/action receipts while the game is running.
            start = subprocess.Popen([*driver, "start", str(archive)], stdout=log, stderr=log, creationflags=subprocess.CREATE_NO_WINDOW)
            wait_for_file(run / "target.json", start)
            ready = True
            trial.stock("match", distance=10)
            opened = subprocess.Popen([*driver, "open", "1"], stdout=log, stderr=log, creationflags=subprocess.CREATE_NO_WINDOW)
            wait_for_file(run / "action-receipts.jsonl", opened)
            trial.controls()
            trial.follow()
            trial.projectile()
            extra_reports = []
            if args.gesture:
                flight_report = run / "yomi-shuriken-in-flight.json"
                trial.close()
                try:
                    subprocess.run([sys.executable, fixture / "ShurikenInFlight.py", run, args.gesture.resolve(), flight_report,
                                    "--shape-key", "committed"], check=True)
                finally:
                    # The subprocess also sent stock observation commands.
                    trial = Trial(run)
                extra_reports = ["--in-flight", flight_report]
            if args.keep_open:
                trial.stock("match", distance=55, projectile=True)
                trial.stock("hover", move="Fireball")
                leave_open = True
            subprocess.run([sys.executable, fixture / "EditorEvidence.py", run, run / "evidence.json", *extra_reports], check=True)
    finally:
        try:
            if ready and not leave_open:
                trial.stock("quit")
        finally:
            trial.close()
    print(f"Published combat editor results: {run / 'evidence.json'}")


if __name__ == "__main__":
    main()
