# F&O Studio for VS Code

**Dynamics 365 Finance & Operations in VS Code, no Visual Studio — with an AI that builds through Microsoft's own metadata API.**

Write, build, deploy and debug X++ on a unified developer environment from VS Code, and let Copilot agents do real D365FO work for developers and functional consultants: every change validated before it saves, and revertible.

[![VS Marketplace](https://vsmarketplacebadges.dev/version-short/MNazmi.xpp-vscode.svg)](https://marketplace.visualstudio.com/items?itemName=MNazmi.xpp-vscode)
[![Installs](https://vsmarketplacebadges.dev/installs-short/MNazmi.xpp-vscode.svg)](https://marketplace.visualstudio.com/items?itemName=MNazmi.xpp-vscode)
[![Open VSX](https://img.shields.io/open-vsx/v/MNazmi/xpp-vscode?label=Open%20VSX)](https://open-vsx.org/extension/MNazmi/xpp-vscode)
[![License: Apache-2.0](https://img.shields.io/github/license/nazmolla/xpp-vscode)](LICENSE)
[![Docs](https://img.shields.io/badge/docs-nazmolla.github.io-blue)](https://nazmolla.github.io/xpp-vscode/docs/)

[![Install in VS Code](https://img.shields.io/badge/Install%20in-VS%20Code-007ACC?logo=visualstudiocode&style=for-the-badge)](https://marketplace.visualstudio.com/items?itemName=MNazmi.xpp-vscode)
[![Get it on Open VSX](https://img.shields.io/badge/Get%20it%20on-Open%20VSX-C160EF?logo=eclipseide&style=for-the-badge)](https://open-vsx.org/extension/MNazmi/xpp-vscode)

In VS Code: open the Extensions view (`Ctrl+Shift+X`) and search **F&O Studio**, or run `code --install-extension MNazmi.xpp-vscode`. VSCodium, Cursor, Windsurf and other VS Code–compatible editors install from Open VSX.

## Why F&O Studio

- **Validated before it saves.** Every create and update by the agents is checked against the request schema, the elements it references, Microsoft's platform validators and rules drawn from Microsoft's own standard objects. A refused write saves nothing: all or nothing, and only in your own models.
- **Every agent change can be undone.** Start a Copilot checkpoint and revert everything the agents changed since (elements, project file, labels), or start one right before a step to undo just that step. Set a scope to limit what Copilot may change; the server enforces both, and Copilot Activity lists every tool call.
- **Only through Microsoft's metadata API.** Elements are read and written with the same metadata API, compiler (xppc, LabelC, xppbp) and scripts as Visual Studio, never as hand-written XML. Projects (`.rnrproj`, `.axpp`) and configurations open in both.
- **Unified developer environment first.** Connect to Environment sets up the machine; then deploy your locally built packages, run database sync, SysTest tests, the debugger (standard code included) and SQL with just-in-time credentials, without Visual Studio. Cloud-hosted and VHD environments work too.
- **A real IDE for people.** Application Explorer, element, form and report designers, form and report preview, Chain of Command navigation, a table data browser and SQL with query plans, and an `.etl` trace analyzer.
- **Agents for the whole team.** [25 Copilot agents](docs/agents.md) for developers and functional consultants, on 47 agent tools: security and license analysis, performance, upgrade readiness, BI and Fabric planning, reports from a scanned form.
- **Open source and free.** Apache-2.0, no telemetry.

## What you can ask the agents

| Ask | Agent | What runs |
| --- | --- | --- |
| "Who can approve purchase orders, and what license does that need?" | F&O Security & License | `xpp_analyze_security`: roles, duties and privileges that reach the entry point, with the license each needs |
| "Add a field *Credit review date* to CustTable, show it on the customer form, then build." | F&O Developer | `xpp_create_object` / `xpp_update_object` (table and form extensions, validated before saving), `xpp_build` |
| "A user gets *Field 'Terms of payment' must be filled in*. Where does it come from?" | F&O Functional Triage | `xpp_find_message_source`: the label, the mandatory fields and the code that raises it |
| "Why is this posting slow? Here is the trace." | F&O Performance | `xpp_analyze_trace` and `xpp_analyze_performance`: hot methods, SQL per method, anti-patterns with fixes |
| "Build a cheque report from this scanned cheque." | F&O Report Builder | `xpp_measure_image`, `xpp_set_report_design`, `xpp_render_report`, `xpp_compare_layout` |
| "Plan a Power BI model for customers and sales orders from Fabric Link." | F&O BI & Fabric Analyst | `xpp_plan_fabric_link`, `xpp_generate_semantic_model`, `xpp_draft_bi_security` |

All 25 agents with an example each: [agents gallery](docs/agents.md). The tools: [agent tools](https://nazmolla.github.io/xpp-vscode/docs/Agent-Tools-Metadata/).

## Screens

![Form designer: CustGroup with the rendered preview](docs/images/form-designer.png)

![Peek Implementations on SalesFormLetter.run: the Chain of Command extensions and handlers](docs/images/implementations.png)

![Who can access the CustGroup menu item: privileges, duties, roles and licenses](docs/images/who-can-access.png)

## Quick start

1. Install F&O Studio and open the **F&O Studio** view in the activity bar (or the **Get started with F&O Studio** walkthrough).
2. On a unified developer environment, run **Connect to Environment…** (Dynamics 365 view): it checks the prerequisites, downloads the metadata and tools, and restores the cross-reference database. On cloud-hosted and VHD environments there is nothing to set up.
3. Browse the **Application Explorer**, open or create a project, or pick an **F&O** agent in Copilot Chat. Start a Copilot checkpoint first if you want to be able to revert.

## Requirements

- Windows and VS Code 1.101 or later.
- A Dynamics 365 Finance & Operations unified developer environment, or a cloud-hosted or VHD environment (run VS Code as administrator there, as Visual Studio does, to build into PackagesLocalDirectory).
- A SQL Server for cross references: LocalDB or any local instance. **Connect to Environment** and **Check Prerequisites** check Windows, .NET Framework 4.8, SQL Server and disk space, and install what's missing from Microsoft.
- GitHub Copilot, for the agents and agent tools (they use VS Code's Copilot APIs; other editors may not offer them).
- Optional: [Power Platform CLI](https://learn.microsoft.com/power-platform/developer/cli/introduction), only for the `(pac)` commands.

## Environments and Visual Studio

The environment connection (where deploy, tests and database access run) is independent of the metadata configuration (application references and custom code folder). **Select Environment…** picks the environment per workspace, **Select Configuration…** its code workspace, and **New Configuration…** creates another one in the shared XPPConfig folder, which Visual Studio's *Manage local XPP configurations* lists too. F&O Studio and Visual Studio use the same configuration files and metadata; F&O Studio changes Visual Studio's active configuration only if you opt in.

## Learn more

- [Documentation](https://nazmolla.github.io/xpp-vscode/docs/): every feature, end-to-end scenarios and ALM guidance.
- [Feature reference](docs/FEATURES.md), including [settings](docs/FEATURES.md#settings) and a [comparison with Visual Studio](docs/FEATURES.md#compared-with-visual-studio).
- [Changelog](CHANGELOG.md) · [Roadmap](docs/ROADMAP.md) · [Issues](https://github.com/nazmolla/xpp-vscode/issues)

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- **What is signed:** the F&O Studio server (`server/bin/XppVsCode.Server.exe`) in the published extension. The [release workflow](.github/workflows/release.yml) builds it from this repository's source on GitHub Actions and submits it to SignPath; the Visual Studio Marketplace signs the extension package itself.
- **Microsoft's assemblies:** the server compiles against Microsoft's Dynamics 365 compiler package, restored from a private feed during the build. They are never part of this repository or the extension; at run time the server loads them from your own Finance and Operations installation.
- **Team roles:** committers and reviewers: [Mohamed Nazmi (@nazmolla)](https://github.com/nazmolla); approvers: [Mohamed Nazmi (@nazmolla)](https://github.com/nazmolla). Contributions from others come as pull requests and are reviewed before they are merged; every signing request is approved by hand.
- **Privacy:** this program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it. It talks to the Finance and Operations and Dataverse environments you connect it to, Microsoft's download service for that environment's tools, and GitHub when you choose **Report Problem**. It collects no telemetry.

## Status

Preview. Licensed under the [Apache License 2.0](LICENSE).

*F&O Studio is an independent project and is not affiliated with or endorsed by Microsoft. Dynamics 365 is a trademark of Microsoft Corporation.*
