# F&O Studio for VS Code

A full Dynamics 365 Finance and Operations (D365FO) development environment in VS Code, with AI built in: write, build, deploy and debug X++ in VS Code without Visual Studio. It covers what the Visual Studio Dynamics 365 tools do: Application Explorer, designers, code editing, build, deploy, debugging, plus agent tools for Copilot.

It works against a unified developer environment (UDE), or on a cloud-hosted (CHE) or VHD environment, and uses the same metadata API, compiler and scripts as Visual Studio, so projects and models move freely between the two.

## Features

- **Application Explorer** with Visual Studio's classic and model views, projects (`.rnrproj`, compatible with Visual Studio), and right-click actions: references, extensions, Chain of Command, compare, hierarchy, ERD.
- **Designers** for every element type with Visual Studio's node order and Properties grid, a form preview rendered like the web client, event handler generation, a label editor and undo/redo.
- **Code editing:** code view of classes, Go to Definition, Find References, implementations of Chain of Command and event handlers, code lens, completion, hover, rename, quick fixes and snippets.
- **Build, test, deploy and debug:** X++ compiler with errors in Problems, best-practice checks, SysTest classes in Test Explorer, deployment packages, database sync and the debugger.
- **Data:** browse table rows, run SQL with an explain plan, and live performance insights; temporary database credentials on unified developer environments, the local AxDB on cloud-hosted and VHD.
- **Analysis:** performance anti-patterns, performance traces (`.etl`) with call trees and SQL per method, upgrade readiness (obsolete APIs), security licenses, access, gaps and segregation of duties, a pre-deploy checklist and Review My Changes for pull requests.
- **AI:** 30+ agent tools for Copilot (read, create and extend metadata through the metadata API, search standard code, analyze security and performance, build, test, query data), 23 Copilot agents for developers and functional consultants, team rules and a Copilot Activity view.

The full list is in the [feature reference](https://github.com/nazmolla/xpp-vscode/blob/main/docs/FEATURES.md). Every feature, end-to-end scenarios and ALM guidance are documented on the [documentation site](https://nazmolla.github.io/xpp-vscode/docs/).

![Application Explorer filtered on CustGroup](docs/images/aot.png)

![Form designer: CustGroup with the rendered preview](docs/images/form-designer.png)

![Peek Implementations on SalesFormLetter.run: the Chain of Command extensions and handlers](docs/images/implementations.png)

## Requirements

- Windows.
- A Dynamics 365 Finance & Operations unified developer environment (**F&O Studio: Connect to Environment** installs the metadata, compiler and FinOps tools), or a cloud-hosted or VHD environment. On a cloud-hosted or VHD environment, run VS Code as administrator, as Visual Studio does, to build into PackagesLocalDirectory.
- A SQL Server for cross references: LocalDB or any SQL Server instance on the machine (Express, Developer or a full edition), as in Visual Studio. **Connect to Environment** checks every prerequisite first (Windows version, .NET Framework 4.8, SQL Server, disk space) and offers to download and install what's missing from Microsoft (LocalDB from SQL Server 2025 Express). **Check Prerequisites** runs the same check on its own.
- Optional: [Power Platform CLI](https://learn.microsoft.com/power-platform/developer/cli/introduction) (`pac`), only for the `(pac)` commands; deploy and database sync don't need it.

## Getting started

1. Open the **X++** view in the activity bar.
2. If the machine isn't set up yet, run **Connect to Environment** from the Dynamics 365 view.
3. Browse **Application Explorer**, or pick a project with **Open D365FO Project…** (or **Create D365FO Project…**); a project is optional.
4. Open elements, build, debug, or ask Copilot in agent mode to work on your model.

## Environments and configurations

The environment connection (where deploy, tests and database access run) is independent of the metadata configuration (the application references and custom code folder). One UDE can have several configurations, for example one per repository, each with its own `ModelStoreFolder`.

Use **Select Environment…** to choose an environment for this workspace, then **Select Configuration…** in the Environment menu to choose its code workspace. **New Configuration…** creates another configuration in the shared XPPConfig folder, with its own runtime links, which is also available in Visual Studio's *Manage local XPP configurations*. The choice belongs to the VS Code workspace and does not change Visual Studio's active configuration unless you opt in.

## Using Visual Studio too

F&O Studio and Visual Studio use the same XPP configuration files and metadata. Configurations created by F&O Studio include Microsoft's required template members, so Visual Studio can list and load them. Each window can use a different custom metadata folder while connecting to the same UDE and application metadata.

## Settings

| Setting | Description |
| --- | --- |
| `xpp.project` | The project (`.rnrproj`) of a project workspace; written by Open Project, ignored in user settings |
| `xpp.environmentUrl` | Dataverse URL of your default unified developer environment (**Select Environment** chooses one per workspace) |
| `xpp.financeAndOperationsUrl` | Web client URL, for Open in Browser and Open Table Browser when the environment's configuration has none |
| `xpp.auth.clientId` | Optional Entra app ID for sign-in |
| `xpp.build.crossReference` | Update cross references while building |
| `xpp.build.runAppCheckerRules` | Run AppChecker rules during the build |
| `xpp.pacPath` | Path to `pac`, for the `(pac)` commands |
| `xpp.debuggerProxyPath` | Path to `Microsoft.Dynamics.AX.DebuggerProxy.exe`, if not in the default location |
| `xpp.erd.depth`, `xpp.erd.direction`, `xpp.erd.fields` | Defaults for the entity relationship diagram (also changeable in the diagram) |
| `xpp.security.sodRulesFile` | Segregation of duties rules (JSON); empty uses the built-in rules |
| `xpp.codeIntelligence.<feature>` | Turn each code intelligence feature on or off (also in the Dynamics 365 view) |
| `xpp.git.baseBranch` | Branch Review My Changes and Show Changed Elements compare with |
| `xpp.usageStatistics` | Count command use locally (never sent anywhere); Show Usage Statistics lists them |

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- **What is signed:** the F&O Studio server (`server/bin/XppVsCode.Server.exe`) in the published extension. The [release workflow](.github/workflows/release.yml) builds it from this repository's source on GitHub Actions and submits it to SignPath; the Visual Studio Marketplace signs the extension package itself.
- **Microsoft's assemblies:** the server compiles against Microsoft's Dynamics 365 compiler package, restored from a private feed during the build. They are never part of this repository or the extension; at run time the server loads them from your own Finance and Operations installation.
- **Team roles:** committers and reviewers: [Mohamed Nazmi (@nazmolla)](https://github.com/nazmolla); approvers: [Mohamed Nazmi (@nazmolla)](https://github.com/nazmolla). Contributions from others come as pull requests and are reviewed before they are merged; every signing request is approved by hand.
- **Privacy:** this program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it. It talks to the Finance and Operations and Dataverse environments you connect it to, Microsoft's download service for that environment's tools, and GitHub when you choose **Report Problem**. It collects no telemetry.

## Status

Preview.

Licensed under the [Apache License 2.0](LICENSE).

*F&O Studio is an independent project and is not affiliated with or endorsed by Microsoft. Dynamics 365 is a trademark of Microsoft Corporation.*
