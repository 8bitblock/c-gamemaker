var estimate = vessel.VesselDeltaV;
if (estimate == null || !estimate.get_IsReady()) throw new InvalidOperationException("Wait for KSP's delta-v calculation to finish.");
ReportState("ksp.dv.current", "Delta-v here", FormattableString.Invariant($"{estimate.get_TotalDeltaVActual():N0} m/s"), "Vessel performance");
ReportState("ksp.dv.vac", "Vacuum delta-v", FormattableString.Invariant($"{estimate.get_TotalDeltaVVac():N0} m/s"), "Vessel performance");
ReportState("ksp.dv.asl", "Sea-level delta-v", FormattableString.Invariant($"{estimate.get_TotalDeltaVASL():N0} m/s"), "Vessel performance");
