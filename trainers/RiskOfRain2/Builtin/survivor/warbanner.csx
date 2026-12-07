int seconds = Inputs.Slider<int>("seconds", 15, 1, 60, 1, "Rally duration (seconds)");
ApplyTimedSurvivorBuff(game.Types.Buffs6.Warbanner, "Warbanner rally", seconds);
