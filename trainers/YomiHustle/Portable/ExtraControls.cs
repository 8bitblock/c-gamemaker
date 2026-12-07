using System;
using System.Collections.Generic;
using System.IO;

namespace YomiPractice
{
    internal static class ExtraControls
    {
        public static bool TryChanges(string action, int amount, IDictionary<string,object> fighter,
            out Dictionary<string,object> edits)
        {
            edits = new Dictionary<string,object>();
            switch (action)
            {
                case "burst-meter":
                    if (amount < 0 || amount > 100)
                        throw new ArgumentOutOfRangeException("amount", "Choose a burst meter percentage from 0 to 100.");
                    if (!FighterControls.Flag(fighter, "burst_enabled") || FighterControls.Number(fighter, "penalty_ticks") > 0)
                        throw new InvalidOperationException("Burst is disabled or this fighter has a penalty.");
                    long capacity = FighterControls.Number(fighter, "MAX_BURST_METER");
                    if (capacity < 1 || FighterControls.Number(fighter, "MAX_BURSTS") != 1)
                        throw new InvalidDataException("The selected fighter does not use the stock single-charge burst meter.");

                    // Stock gain_burst() converts a full meter to one charge and resets the partial meter.
                    edits.Add("burst_meter", amount == 100 ? 0L : capacity * amount / 100);
                    edits.Add("bursts_available", amount == 100 ? 1L : 0L);
                    return true;

                case "free-cancels":
                    long limit = FighterControls.Number(fighter, "num_feints");
                    if (amount < 0 || amount > limit)
                        throw new ArgumentOutOfRangeException("amount", "Choose 0 to " + limit + " free cancels for this fighter.");
                    edits.Add("feints", (long)amount);
                    return true;

                case "di":
                case "parry":
                    if (amount != 0 && amount != 1)
                        throw new ArgumentOutOfRangeException("amount", "Choose Off or On.");
                    string field = action == "di" ? "di_enabled" : "always_perfect_parry";
                    FighterControls.Flag(fighter, field);
                    edits.Add(field, amount == 1);
                    return true;

                default:
                    edits = null;
                    return false;
            }
        }

        public static string FormatResult(string action, int side, IDictionary<string,object> after)
        {
            string prefix = "P" + side + " · ";
            switch (action)
            {
                case "burst-meter":
                    return prefix + "Burst charges " + FighterControls.Number(after, "bursts_available") + "/" +
                        FighterControls.Number(after, "MAX_BURSTS") + " · Partial meter " + FighterControls.Number(after, "burst_meter") +
                        "/" + FighterControls.Number(after, "MAX_BURST_METER");
                case "free-cancels":
                    return prefix + "Free cancels " + FighterControls.Number(after, "feints") + "/" + FighterControls.Number(after, "num_feints");
                case "di":
                    return prefix + "Directional influence for new inputs " + (FighterControls.Flag(after, "di_enabled") ? "on" : "off");
                case "parry":
                    return prefix + "Perfect parry assist " + (FighterControls.Flag(after, "always_perfect_parry") ? "on" : "off");
                default:
                    return null;
            }
        }
    }
}
