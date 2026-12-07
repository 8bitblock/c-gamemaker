int side = Inputs.Slider<int>("fighter", 1, 1, 2, 1, "Fighter (host before Steam challenge or non-Steam fighter pick)");
int amount = Inputs.Slider<int>("percent", 100, 1, 100, 1, "Health % (host accepts even 2–100)");
await YomiCommand("health", "Health", side, amount);
