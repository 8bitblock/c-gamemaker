int seconds = Inputs.Slider<int>("seconds", 10, 1, 60, 1, "Armor duration (seconds)");
ApplyTimedSurvivorBuff(game.Types.Buffs6.ElephantArmorBoost, "Jade Elephant armor", seconds);
