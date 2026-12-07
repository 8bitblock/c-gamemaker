int side = Inputs.Slider<int>("fighter", 1, 1, 2, 1, "Singleplayer fighter (host setup affects both)");
int amount = Inputs.Slider<int>("enabled", 1, 0, 1, 1, "0 off, 1 on (host before Steam challenge or non-Steam pick)");
await YomiCommand("resources", "Infinite resources", side, amount);
