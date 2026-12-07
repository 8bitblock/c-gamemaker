var orbit = vessel.get_orbit() ?? throw new InvalidOperationException("No orbit is available for the active vessel.");
double eccentricity = orbit.eccentricity;
if (!double.IsFinite(eccentricity) || eccentricity < 0) throw new InvalidOperationException("The orbit solution is unavailable.");
ReportState("ksp.periapsis", "Periapsis altitude", FormattableString.Invariant($"{orbit.get_PeA():N0} m"), "Orbit");
ReportState("ksp.apoapsis", "Apoapsis altitude", eccentricity < 1 ? FormattableString.Invariant($"{orbit.get_ApA():N0} m") : "Open trajectory", "Orbit");
ReportState("ksp.period", "Orbital period", eccentricity < 1 ? FormattableString.Invariant($"{orbit.period:N1} s") : "Open trajectory", "Orbit");
ReportState("ksp.inclination", "Inclination", FormattableString.Invariant($"{orbit.inclination:0.###}°"), "Orbit");
ReportState("ksp.eccentricity", "Eccentricity", FormattableString.Invariant($"{eccentricity:0.#####}"), "Orbit");
