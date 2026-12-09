# Third-party licences

SnelsonServer MailBridge uses the third-party components listed below. The build scripts copy this
file and the full licence texts in `docs/third-party/` into the `licences\` folder of every
installation; the texts are named in the tables by the file name they have there.

**How this list was verified.** On 2026-12-09, for every package at the exact version listed:

* the licence, the copyright line and the source repository (with its commit, where the package
  names one) were read from the package's own `.nuspec` in the NuGet package folder of the build;
* the set of packages that is shipped was read from the `packages.lock.json` files of the four
  published projects (`scripts/publish-projects.txt`), so it includes every transitive package;
* the licence text was copied from the package itself where the package carries one, and otherwise
  from the project's repository at the commit or tag the package names. Each text file begins with
  a few lines that say exactly where it came from; below those lines the text is unmodified.

Nothing here is legal advice.

**Keeping it true.** A change to `Directory.Packages.props`, to a lock file or to the pinned .NET
SDK (`global.json`) can change what is shipped. Three checks fail until this file and
`docs/third-party/` are brought up to date:

* the test `Every_shipped_package_is_listed_with_its_version_and_a_licence_text_that_exists`
  (`tests/MailBridge.Host.Tests`) compares sections 1 and 2 with `Directory.Packages.props` and the
  lock files of the published projects;
* `deploy/tests/Test-DeployLogic.ps1` checks that every licence text named here exists and that
  every text in `docs/third-party/` is named here;
* `scripts/build.ps1` and `scripts/build.sh` stop when a licence text named here is missing from the
  layout they produce.

The texts for the .NET runtime (section 3) are copies for runtime 10.0.15, the version the pinned SDK
publishes. They are not checked automatically against the runtime version: refresh them when
`global.json` changes.

## 1. Packages referenced directly (`Directory.Packages.props`)

| Package | Version | Licence (SPDX) | Shipped to customers | Licence text in `licences\` |
| --- | --- | --- | --- | --- |
| MailKit | 5.0.0 | MIT | Yes | `MailKit-LICENSE.txt` |
| MimeKit.Core | 5.0.0 | MIT | Yes | `MimeKit-LICENSE.txt` |
| Microsoft.Data.Sqlite | 10.0.15 | MIT | Yes | `Microsoft.Data.Sqlite-LICENSE.txt` |
| Microsoft.Identity.Client | 4.93.0 | MIT | Yes | `Microsoft.Identity.Client-LICENSE.txt` |
| Microsoft.Identity.Client.Broker | 4.93.0 | MIT | Yes | `Microsoft.Identity.Client-LICENSE.txt` |
| Microsoft.Identity.Client.Extensions.Msal | 4.93.0 | MIT | Yes | `Microsoft.Identity.Client-LICENSE.txt` |
| System.Security.Cryptography.ProtectedData | 10.0.15 | MIT | Yes | `dotnet-runtime-LICENSE.txt`, `dotnet-runtime-THIRD-PARTY-NOTICES.txt` |
| System.Security.Cryptography.Pkcs | 10.0.15 | MIT | Yes | `dotnet-runtime-LICENSE.txt`, `dotnet-runtime-THIRD-PARTY-NOTICES.txt` |
| System.IO.Pipes.AccessControl | 5.0.0 | MIT (not re-verified, see note) | No (referenced by no project) | none needed |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | Yes | `CommunityToolkit.Mvvm-LICENSE.txt`, `CommunityToolkit.Mvvm-THIRD-PARTY-NOTICES.txt` |
| XstReader.Api | 1.0.6 | MS-PL | Yes | `XstReader-LICENSE.txt` |
| Microsoft.NET.Test.Sdk | 18.12.0 | MIT | No (tests only) | none needed |
| xunit | 2.9.3 | Apache-2.0 | No (tests only) | none needed |
| xunit.runner.visualstudio | 4.0.2 | Apache-2.0 | No (tests only) | none needed |

Notes:

* **XstReader.Api is under the Microsoft Public License (MS-PL)**, not MIT. MS-PL is a permissive
  licence with conditions that differ from MIT (among them: source-form redistribution must be
  under MS-PL itself, and binary redistribution must be under a licence that complies with MS-PL).
  Have this reviewed before release.
* **System.IO.Pipes.AccessControl** has a version in `Directory.Packages.props`, but no project
  references it, so it is neither restored nor shipped and no lock file names it. Its licence was
  therefore not read from the package in this review; the entry can be removed from
  `Directory.Packages.props`.
* `System.Security.Cryptography.ProtectedData` and `System.Security.Cryptography.Pkcs` are built
  from the same source as the .NET runtime (the packages name the same repository and commit) and
  carry the same third-party notices file, byte for byte; the runtime's texts cover them.

## 2. Transitive packages that are shipped

From the lock files of `MailBridge.Cli`, `MailBridge.App`, `MailBridge.Agent` and
`MailBridge.OutlookHelper`.

| Package | Version | Licence | Brought in by | Licence text in `licences\` |
| --- | --- | --- | --- | --- |
| Microsoft.Data.Sqlite.Core | 10.0.15 | MIT | Microsoft.Data.Sqlite | `Microsoft.Data.Sqlite-LICENSE.txt` |
| SQLitePCLRaw.bundle_e_sqlite3 | 2.1.13 | Apache-2.0 | Microsoft.Data.Sqlite | `SQLitePCLRaw-LICENSE.txt` |
| SQLitePCLRaw.core | 2.1.13 | Apache-2.0 | Microsoft.Data.Sqlite | `SQLitePCLRaw-LICENSE.txt` |
| SQLitePCLRaw.lib.e_sqlite3 | 2.1.13 | Apache-2.0 (packaging); SQLite itself is in the public domain | Microsoft.Data.Sqlite | `SQLitePCLRaw-LICENSE.txt`, `SQLite-PUBLIC-DOMAIN.txt` |
| SQLitePCLRaw.provider.e_sqlite3 | 2.1.13 | Apache-2.0 | Microsoft.Data.Sqlite | `SQLitePCLRaw-LICENSE.txt` |
| Microsoft.Identity.Client.NativeInterop | 0.20.7 | Microsoft Software License Terms (a licence file in the package, **not** an open-source licence) | Microsoft.Identity.Client.Broker | `Microsoft.Identity.Client.NativeInterop-LICENSE.txt` |
| Microsoft.IdentityModel.Abstractions | 8.14.0 | MIT | Microsoft.Identity.Client | `Microsoft.IdentityModel.Abstractions-LICENSE.txt` |

Notes:

* **Microsoft.Identity.Client.NativeInterop** contains the native `msalruntime` libraries used for
  sign-in through the Windows account broker. It is licensed under Microsoft's own terms, which
  permit distribution with an application under conditions set out in the text. Have those
  conditions reviewed before release.
* `SQLitePCLRaw.lib.e_sqlite3` contains a native build of SQLite. The statement of the SQLite
  authors that it is in the public domain is quoted in `SQLite-PUBLIC-DOMAIN.txt` from
  <https://www.sqlite.org/copyright.html> (retrieved 2026-12-09).
* The SQLitePCL.raw repository has no tag for version 2.1.13; the Apache-2.0 text was taken from its
  default branch, and the copyright line is the one the packages declare.

## 3. Runtime redistributed with the product

Every program is published self-contained, so the .NET runtime is part of the installation.

| Component | Version | Licence | Licence text in `licences\` |
| --- | --- | --- | --- |
| .NET runtime (`Microsoft.NETCore.App.Runtime.win-x64` and `win-x86`) | 10.0.15 | MIT, with the third-party notices that accompany it | `dotnet-runtime-LICENSE.txt`, `dotnet-runtime-THIRD-PARTY-NOTICES.txt` |
| .NET Windows Desktop runtime (`Microsoft.WindowsDesktop.App.Runtime.win-x64`; WPF, used by the desktop application) | 10.0.15 | MIT | `dotnet-windowsdesktop-LICENSE.txt` |

The texts are the files inside the runtime packs. The x86 runtime pack (used by the 32-bit Outlook
helper) carries the same two files as the x64 one.

## 4. Transitive packages used by the tests only (not shipped)

| Package | Version | Licence (SPDX) |
| --- | --- | --- |
| Microsoft.CodeCoverage | 18.12.0 | MIT |
| Microsoft.TestPlatform.ObjectModel | 18.12.0 | MIT |
| Microsoft.TestPlatform.TestHost | 18.12.0 | MIT |
| xunit.abstractions | 2.0.3 | The package declares only a licence URL (`https://raw.githubusercontent.com/xunit/xunit/master/license.txt`), not an SPDX identifier; the xunit project is Apache-2.0 |
| xunit.analyzers | 1.18.0 | Apache-2.0 |
| xunit.assert | 2.9.3 | Apache-2.0 |
| xunit.core | 2.9.3 | Apache-2.0 |
| xunit.extensibility.core | 2.9.3 | Apache-2.0 |
| xunit.extensibility.execution | 2.9.3 | Apache-2.0 |

## 5. Build-time tools (not shipped to customers)

| Tool | Version | Licence | Verified | Notes |
| --- | --- | --- | --- | --- |
| WiX Toolset SDK (`WixToolset.Sdk`) | 7.0.1 | Source: MS-RL. NuGet binary release: `OSMFEULA.txt` (Open Source Maintenance Fee EULA) | Yes (package metadata declares the licence file `OSMFEULA.txt`; MS-RL per `docs/compatibility.md` section 10) | Builds the MSI. Using the binary release for revenue-generating work by an organisation with annual gross revenue of US$10,000 or more requires the maintenance fee and explicit EULA acceptance (`wix7`). See `installer/README.md`. |
| WiX Util extension (`WixToolset.Util.wixext`) | 7.0.1 | As above (`OSMFEULA.txt`) | Yes (package metadata) | Its custom-action DLL **is embedded in the MSI** and runs during installation (`util:CloseApplication`). It is not installed onto the computer. Confirm with the WiX licence review whether this embedding carries any notice obligation. |
| .NET SDK | 10.0.404 | MIT | Not verified in this review | Build tool. |

The MSI packages produced by WiX are conventionally regarded as not being subject to MS-RL; that
reading was not confirmed from a fetched page (see `docs/compatibility.md`).

## 6. What remains for a release review

* The conditions of MS-PL (XstReader.Api) and of the Microsoft Software License Terms
  (Microsoft.Identity.Client.NativeInterop) have been shipped but not legally reviewed.
* The WiX points in section 5.
* Whether the publish layout contains anything not named above. The layout is what
  `scripts/build.ps1` records, file by file, in `artifacts\installer\build-manifest.json`.
