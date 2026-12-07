int seconds = Inputs.Slider<int>("seconds", 6, 1, 60, 1, "Cloak duration (seconds)");
ApplyTimedSurvivorBuff(game.Types.Buffs6.Cloak, "Cloak", seconds);
