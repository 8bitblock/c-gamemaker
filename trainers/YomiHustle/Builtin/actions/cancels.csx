int side = Inputs.Slider<int>("fighter", 1, 1, 2, 1, "Fighter (1 or 2)");
await YomiCommand("cancels", "Free cancels", side);
