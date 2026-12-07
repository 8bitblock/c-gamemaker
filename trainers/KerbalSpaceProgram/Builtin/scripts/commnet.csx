var connection = vessel.get_Connection();
if (connection == null || !connection.networkInitialised)
    throw new InvalidOperationException("CommNet is unavailable or still initializing for this vessel.");
ReportState("ksp.comms.home", "Connection to home", connection.IsConnectedHome ? "Connected" : "Disconnected", "CommNet");
ReportState("ksp.comms.control", "Control state", connection.get_ControlState().ToString(), "CommNet");
ReportState("ksp.comms.signal", "Signal strength", FormattableString.Invariant($"{connection.get_SignalStrength():P1}"), "CommNet");
