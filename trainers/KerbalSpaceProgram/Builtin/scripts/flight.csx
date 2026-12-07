var planet = vessel.get_mainBody() ?? throw new InvalidOperationException("The vessel has no reference body.");
ReportState("ksp.vessel", "Active vessel", vessel.vesselName, planet.bodyName);
ReportState("ksp.situation", "Situation", vessel.situation.ToString(), "Flight");
ReportState("ksp.crew", "Crew aboard", $"{vessel.GetCrewCount()} / {vessel.GetCrewCapacity()}", "Flight");
ReportState("ksp.altitude", "Altitude above sea level", FormattableString.Invariant($"{vessel.altitude:N0} m"), "Flight");
ReportState("ksp.radar", "Radar altitude", FormattableString.Invariant($"{vessel.radarAltitude:N0} m"), "Flight");
ReportState("ksp.velocity", "Surface / vertical speed", FormattableString.Invariant($"{vessel.srfSpeed:N1} / {vessel.verticalSpeed:N1} m/s"), "Flight");
ReportState("ksp.mass", "Vessel mass", FormattableString.Invariant($"{vessel.GetTotalMass():N2} t"), "Flight");
