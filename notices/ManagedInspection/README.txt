Managed field inspection dependencies
====================================

packages.json lists the exact 19 restored NuGet packages used by the trainer
worker's managed inspection implementation. Package versions, copyright,
repository URLs and repository commits were read from the restored packages'
.nuspec files. The inventory was checked against the trainer worker's
obj/project.assets.json package entries.

IncludedLicenseFiles maps each package to its included license and notices.
LicenseSource links to the license at that package's declared repository
commit, except ProtectedData 4.5.0, whose license is copied from its package.
The generic NuGet LicenseUrl and project Source fields are retained as package
metadata; use LicenseSource for the version-specific license provenance.

ClrMD-MIT.txt is the .NET Foundation and Contributors MIT license from ClrMD.
DiagnosticsClient-MIT.txt is the license from the diagnostics repository.
DotNetLibraries-MIT.txt is the license for the 10.0.3 .NET libraries.
Microsoft-MIT.txt is the Azure SDK's 2015 Microsoft MIT license; its text was
checked against all three Azure SDK commits recorded in packages.json.
MSAL-MIT.txt and IdentityModel-MIT.txt preserve their respective Microsoft
Corporation copyright notices from the recorded repository commits.

Package-prefixed LICENSE.TXT and THIRD-PARTY-NOTICES.TXT files are copied
unchanged from the exact restored packages. Their hashes were checked against
the corresponding NuGet cache files. ProtectedData 4.5.0 does not declare an
SPDX license expression or repository commit in its .nuspec; its MIT license
is identified from the included package LICENSE.TXT instead.

Keep this directory with redistributed Trainer Studio packages. The publish
script copies the repository notices directory into the portable package.
These notices cover managed inspection dependencies; other application and
runtime notices remain in the parent notices directory and worker licenses.
