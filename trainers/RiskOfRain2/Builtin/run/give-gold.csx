int amount = Inputs.Number<int>("amount", 1000, "Gold to give (1–100,000)");
if (amount < 1 || amount > 100000) throw new InvalidOperationException("Choose 1 to 100,000 gold.");
uint before = master.get_money();
if (before > uint.MaxValue - (uint)amount) throw new InvalidOperationException("This grant would exceed the gold limit.");
master.GiveMoney((uint)amount);
uint after = master.get_money();
ReportState("ror2.gold", "Gold", $"{after}", "Local survivor");
Log($"Awarded {amount} gold. Wallet: {before} → {after}. Gold-converting items can redirect the award.");
