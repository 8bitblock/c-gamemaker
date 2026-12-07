int side = Inputs.Slider<int>("fighter", 1, 1, 2, 1, "Fighter (host before Steam challenge or non-Steam fighter pick)");
int amount = Inputs.Slider<int>("bars", 3, 0, 9, 1, "Current or starting super bars (0–9)");
await YomiCommand("super", "Super bars", side, amount);
