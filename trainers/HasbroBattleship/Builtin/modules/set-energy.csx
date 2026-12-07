int amount = Inputs.Slider<int>("amount", 10, 0, 99, 1, "Your battle energy");
if (amount < 0 || amount > 99) throw new InvalidOperationException("Choose 0 to 99 energy.");
RequireHumanTurn();
int before = human.get_Energy();
int delta = amount - before;
if (delta != 0)
{
    // ActionGiveEnergy is the game's own synchronized mutation. It is delivered to the
    // remote player in online and local multiplayer instead of changing only this client.
    string json = "{\"tid\":" + JsonQuote(api.Types.ActionGiveEnergy.TYPE_ID) +
        ",\"pid\":" + JsonQuote(human.get_playerId()) +
        ",\"m_Energy\":" + delta.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        ",\"m_Reason\":2}";
    var action = api.Types.ActionGiveEnergy.DeserialiseJson(json);
    ExecuteSynchronizedAction(action, "Commander energy");
}
int confirmed = human.get_Energy();
if (confirmed != amount) throw new InvalidOperationException($"The game now reports {confirmed} energy. Check the turn before repeating.");
ReportState("battleship.energy", "Commander energy", confirmed.ToString(), isMultiplayer ? "Your fleet · synchronized" : "Your fleet");
