# Debugger components

The host and debugger implementation are original project code. No dnSpy/dnSpyEx engine, GPL debugger foundation, or Microsoft vsdbg binary is included.

| Component | Pinned version | License | Purpose |
| --- | --- | --- | --- |
| [ClrDebug](https://github.com/lordmilko/ClrDebug) | 0.4.2 / 9628778ff761b2e466ca3199392cbd3de6de5bc5 | MIT | ICorDebug and runtime startup wrappers |
| [dnlib](https://github.com/0xd4d/dnlib) | 4.5.0 / c78d296c522aae0520df2afd825d48266321cf36 | MIT | Metadata and managed Windows PDB reader |
| [Microsoft.Diagnostics.DbgShim](https://github.com/dotnet/diagnostics) | 9.0.661903 / d7b455b46332b31fd9ba3a3f3e020387984c511a | MIT | Architecture-matched CoreCLR debugger bootstrap |
| [Mono.Debugger.Soft](https://github.com/mono/debugger-libs) | e7fbb713d156d11193ed404783ad6fe9c4042a6d | MIT | Mono soft-debugger client, vendored with original source and license |
| [Mono.Cecil](https://github.com/jbevain/cecil) | 0.11.6 | MIT | Mono debugger metadata dependency |
| [Microsoft.SymbolStore and Microsoft.FileFormats](https://github.com/dotnet/symstore) | 1.0.411401 / c4fbbf397c3b51ddbd0824950bbe8ae5633ccf10 | MIT | Mono debugger symbol dependencies |

Complete notices are in the adjacent `Licenses` directory. .NET runtime components use their SDK-supplied notices when published self-contained.

Unity preparation optionally downloads the unmodified [UnityDoorstop 4.6.0](https://github.com/NeighTools/UnityDoorstop/releases/tag/v4.6.0) release. It is **LGPL 2.1**, separately replaceable, and is not linked into the proprietary application. Preparation places its full license and source reference beside the installed component. Redistribution of that component must continue to satisfy its own license. Its source is available at the pinned release tag; do not relicense it under the host application's license.
