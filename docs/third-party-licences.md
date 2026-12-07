# Third-party licences

SnelsonServer MailBridge uses the third-party components listed below. This file is copied into
the `licences\` folder of every installation by the build scripts.

**How this list was verified.** On 2026-12-07 the licence metadata of each package *at the exact
version listed* was read from the package's own `.nuspec` on nuget.org
(`https://api.nuget.org/v3-flatcontainer/<id>/<version>/<id>.nuspec`). "Licence" is the SPDX
expression declared by the package author there. Nothing below is legal advice; the full licence
texts are at `https://licenses.nuget.org/<identifier>` and in each project's repository.

**Scope and limits.**

* Section 1 covers every package in `Directory.Packages.props`.
* Section 2 covers the transitive packages visible in the `packages.lock.json` files that existed
  on that date. The application projects (UI, agent, CLI, Outlook helper) were still being written,
  so **the transitive dependencies of MailKit, the Microsoft.Identity.Client packages,
  CommunityToolkit.Mvvm and XstReader.Api are not yet listed**. Regenerate this file from the
  final lock files before a release (for example with `dotnet list package --include-transitive`)
  and add any licence texts or notices that those licences require to be shipped.
* Licences such as MIT and Apache-2.0 require their copyright and licence notices to accompany
  redistributed binaries. This file names the licences; shipping the full notice texts
  (a `THIRD-PARTY-NOTICES.txt` at the repository root is picked up automatically by the build
  scripts) remains to be done before release.

## 1. Packages referenced directly (`Directory.Packages.props`)

| Package | Version | Licence (SPDX) | Verified | Shipped to customers | Project |
| --- | --- | --- | --- | --- | --- |
| MailKit | 5.0.0 | MIT | Yes | Yes | <https://github.com/jstedfast/MailKit> |
| MimeKit.Core | 5.0.0 | MIT | Yes | Yes | <https://github.com/jstedfast/MimeKit> |
| Microsoft.Data.Sqlite | 10.0.15 | MIT | Yes | Yes | <https://github.com/dotnet/efcore> |
| Microsoft.Identity.Client | 4.93.0 | MIT | Yes | Yes | <https://github.com/AzureAD/microsoft-authentication-library-for-dotnet> |
| Microsoft.Identity.Client.Broker | 4.93.0 | MIT | Yes | Yes | same repository |
| Microsoft.Identity.Client.Extensions.Msal | 4.93.0 | MIT | Yes | Yes | same repository |
| System.Security.Cryptography.ProtectedData | 10.0.15 | MIT | Yes | Yes | <https://github.com/dotnet/runtime> |
| System.IO.Pipes.AccessControl | 5.0.0 | MIT | Yes | Yes | <https://github.com/dotnet/runtime> |
| CommunityToolkit.Mvvm | 8.4.2 | MIT | Yes | Yes | <https://github.com/CommunityToolkit/dotnet> |
| XstReader.Api | 1.0.6 | MS-PL | Yes | Yes | <https://github.com/iluvadev/XstReader> |
| Microsoft.NET.Test.Sdk | 18.12.0 | MIT | Yes | No (tests only) | <https://github.com/microsoft/vstest> |
| xunit | 2.9.3 | Apache-2.0 | Yes | No (tests only) | <https://github.com/xunit/xunit> |
| xunit.runner.visualstudio | 4.0.2 | Apache-2.0 | Yes | No (tests only) | <https://github.com/xunit/visualstudio.xunit> |

Notes:

* **XstReader.Api is under the Microsoft Public License (MS-PL)**, not MIT. MS-PL is a permissive
  licence with conditions that differ from MIT (among them: source-form redistribution must be
  under MS-PL itself, and binary redistribution must be under a licence that complies with MS-PL).
  Have this reviewed before release.
* "Project" links are for convenience and were not individually verified; the licence column was.
* The native Microsoft.Identity.Client.Broker runtime components and any other native binaries
  brought in by these packages are covered by the transitive review that is still outstanding.

## 2. Transitive packages known so far

From the lock files of `MailBridge.Core`, `MailBridge.Storage`, `MailBridge.Engine` and the tests.

| Package | Version | Licence (SPDX) | Verified | Shipped to customers |
| --- | --- | --- | --- | --- |
| Microsoft.Data.Sqlite.Core | 10.0.15 | MIT | Yes | Yes |
| SQLitePCLRaw.bundle_e_sqlite3 | 2.1.13 | Apache-2.0 | Yes | Yes |
| SQLitePCLRaw.core | 2.1.13 | Apache-2.0 | Yes | Yes |
| SQLitePCLRaw.lib.e_sqlite3 | 2.1.13 | Apache-2.0 | Yes | Yes |
| SQLitePCLRaw.provider.e_sqlite3 | 2.1.13 | Apache-2.0 | Yes | Yes |
| Microsoft.CodeCoverage | 18.12.0 | MIT | Yes | No (tests only) |
| Microsoft.TestPlatform.ObjectModel | 18.12.0 | MIT | Yes | No (tests only) |
| Microsoft.TestPlatform.TestHost | 18.12.0 | MIT | Yes | No (tests only) |
| xunit.abstractions | 2.0.3 | **Not verified as an SPDX identifier**: the package declares only a licence URL (`https://raw.githubusercontent.com/xunit/xunit/master/license.txt`); the xunit project is Apache-2.0 | Partly | No (tests only) |
| xunit.analyzers | 1.18.0 | Apache-2.0 | Yes | No (tests only) |
| xunit.assert | 2.9.3 | Apache-2.0 | Yes | No (tests only) |
| xunit.core | 2.9.3 | Apache-2.0 | Yes | No (tests only) |
| xunit.extensibility.core | 2.9.3 | Apache-2.0 | Yes | No (tests only) |
| xunit.extensibility.execution | 2.9.3 | Apache-2.0 | Yes | No (tests only) |

`SQLitePCLRaw.lib.e_sqlite3` contains a native build of the SQLite library. SQLite itself is
stated by its authors to be in the public domain; this was **not verified** from a fetched page
in this review.

## 3. Runtime redistributed with the product

| Component | Licence | Verified | Notes |
| --- | --- | --- | --- |
| .NET 10 runtime and Windows Desktop runtime (self-contained publish) | MIT, plus the third-party notices shipped with the runtime | **Not verified in this review** | Every self-contained publish redistributes the runtime. The runtime's own `LICENSE.txt` and `ThirdPartyNotices.txt` should be included in `licences\`; confirm whether the publish output already contains them. |

## 4. Build-time tools (not shipped to customers)

| Tool | Version | Licence | Verified | Notes |
| --- | --- | --- | --- | --- |
| WiX Toolset SDK (`WixToolset.Sdk`) | 7.0.1 | Source: MS-RL. NuGet binary release: `OSMFEULA.txt` (Open Source Maintenance Fee EULA) | Yes (package metadata declares the licence file `OSMFEULA.txt`; MS-RL per `docs/compatibility.md` section 10) | Builds the MSI. Using the binary release for revenue-generating work by an organisation with annual gross revenue of US$10,000 or more requires the maintenance fee and explicit EULA acceptance (`wix7`). See `installer/README.md`. |
| WiX Util extension (`WixToolset.Util.wixext`) | 7.0.1 | As above (`OSMFEULA.txt`) | Yes (package metadata) | Its custom-action DLL **is embedded in the MSI** and runs during installation (`util:CloseApplication`). It is not installed onto the computer. Confirm with the WiX licence review whether this embedding carries any notice obligation. |
| .NET SDK | 10.0.404 | MIT | Not verified in this review | Build tool. |

The MSI packages produced by WiX are conventionally regarded as not being subject to MS-RL; that
reading was not confirmed from a fetched page (see `docs/compatibility.md`).
