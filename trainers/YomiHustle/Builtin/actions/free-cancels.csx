int side = Inputs.Slider<int>("fighter", 1, 1, 2, 1, "Fighter (1 or 2)");
int amount = Inputs.Slider<int>("count", 2, 0, 2, 1, "Free cancels");
await YomiCommand("free-cancels", "Free cancels", side, amount);
