#load "../support/set-player-speed.csx"
int percent = Inputs.Slider<int>("percent", 150, 50, 300, 10, "47's movement speed (%)");
SetPlayerSpeed(percent);
