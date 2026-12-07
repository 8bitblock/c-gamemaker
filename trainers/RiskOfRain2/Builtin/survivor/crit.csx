int seconds = Inputs.Slider<int>("seconds", 8, 1, 60, 1, "Critical strike duration (seconds)");
ApplyTimedSurvivorBuff(game.Types.Buffs6.FullCrit, "Full crit", seconds);
