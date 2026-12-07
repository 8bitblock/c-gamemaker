int side = Inputs.Slider<int>("fighter", 1, 1, 2, 1, "Fighter");
await YomiCommand("combat-open", "Combat editor", side);
