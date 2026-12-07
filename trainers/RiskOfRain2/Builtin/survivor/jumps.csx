int jumps = Inputs.Slider<int>("jumps", 2, 1, 8, 1, "Base jumps for this body");
if (jumps < 1 || jumps > 8) throw new InvalidOperationException("Choose one to eight base jumps.");
if (body.characterMotor == null) throw new InvalidOperationException("This survivor has no character motor.");
body.baseJumpCount = jumps;
body.RecalculateStats();
int basis = body.baseJumpCount, total = body.maxJumpCount;
if (basis != jumps) throw new InvalidOperationException($"The game reported {basis} base jumps after requesting {jumps}.");
ReportState("ror2.jumps", "Jump allowance", $"{basis} base, {total} with current bonuses", "Survivor");
