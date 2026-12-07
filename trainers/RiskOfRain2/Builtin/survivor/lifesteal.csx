int seconds = Inputs.Slider<int>("seconds", 8, 1, 60, 1, "Life steal duration (seconds)");
ApplyTimedSurvivorBuff(game.Types.Buffs6.LifeSteal, "Life steal", seconds);
