int side = Inputs.Slider<int>("fighter", 1, 1, 2, 1, "Fighter (1 or 2)");
int amount = Inputs.Slider<int>("percent", 100, 0, 100, 1, "Burst meter (%)");
await YomiCommand("burst-meter", "Burst meter", side, amount);
