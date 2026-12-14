# Discoverability

Where F&O Studio is listed, what keeps the listings current, and the one-time steps only the owner can do (they need a browser sign-in).

## Done

- **GitHub repository:** description, homepage (the Marketplace page) and 20 topics (`dynamics-365`, `d365fo`, `x-plus-plus`, `mcp-server`, `copilot`, `claude`...). Change them with `gh repo edit nazmolla/xpp-vscode`.
- **Marketplace keywords:** 30 in `package.json` (the most the Marketplace shows). README and the first paragraph of `docs/FEATURES.md` name "Dynamics 365 Finance and Operations (D365FO)" and "X++ in VS Code".
- **For LLMs and crawlers:** every docs build (`.github/workflows/docs.yml`, `site/llms.py`) writes to the root of the Pages site:
  - https://nazmolla.github.io/xpp-vscode/llms.txt: summary and a link to every documentation page ([llmstxt.org](https://llmstxt.org) format);
  - https://nazmolla.github.io/xpp-vscode/llms-full.txt: `docs/FEATURES.md` (latest "What's new" only) and the agent tool list from `server/Resources/Tools.json`;
  - `robots.txt` (allow all, sitemap). MkDocs writes the sitemap: https://nazmolla.github.io/xpp-vscode/docs/sitemap.xml. Crawlers only read `robots.txt` at a domain root, so submit the sitemap in Google Search Console and Bing Webmaster Tools once if you want faster indexing.
- **Awesome lists:** pull requests to [TensorBlock/awesome-mcp-servers#9752](https://github.com/TensorBlock/awesome-mcp-servers/pull/9752) and [viatsko/awesome-vscode#608](https://github.com/viatsko/awesome-vscode/pull/608).
- **Release workflow:** publishes the VSIX to Open VSX when the secret `OVSX_PAT` exists (below); without it the step only warns.

## Once, in the browser

1. **Open VSX** (VSCodium, Cursor, Windsurf and other VS Code forks install from it):
   1. Sign in at https://open-vsx.org with GitHub and accept the publisher agreement (profile page).
   2. Create the namespace `MNazmi` and claim it: https://open-vsx.org/user-settings/namespaces, then open an issue at https://github.com/EclipseFdn/open-vsx.org/issues/new/choose ("Claim namespace ownership") so it shows as verified.
   3. Create an access token at https://open-vsx.org/user-settings/tokens and save it as the repository secret `OVSX_PAT` (Settings > Secrets and variables > Actions). The next release tag publishes there; to publish the current release now, run `npx ovsx publish xpp-vscode-X.Y.Z.vsix -p <token>` with the release's VSIX.
2. **Glama** (https://glama.ai/mcp/servers > Add MCP Server, sign in with GitHub): paste `https://github.com/nazmolla/xpp-vscode`, name "F&O Studio", description "Dynamics 365 Finance and Operations (D365FO) X++ development tools for agents: metadata through Microsoft's metadata API, X++ code search, references, build, best practice, performance, security and SSRS reports. Windows; needs a D365FO development environment." Glama tries to start servers in a Linux sandbox, which this Windows server can't pass, so expect a listing without a quality score. Once listed, [punkpeye/awesome-mcp-servers](https://github.com/punkpeye/awesome-mcp-servers) accepts a pull request (it requires a link to the Glama listing in the README and the PR).
3. **mcp.so** (https://mcp.so/submit, sign in): name "F&O Studio", URL `https://github.com/nazmolla/xpp-vscode`, the description above.
4. **Smithery** (https://smithery.ai/new) lists local servers only as an MCPB bundle, and **PulseMCP** (https://www.pulsemcp.com/submit) has paused submissions and imports from the Official MCP Registry. Both come with the Claude product below.

## Official MCP Registry and the Claude directory

The Official MCP Registry listing (`server.json`, an `.mcpb` package with its SHA-256, GitHub OIDC login in the release workflow) is published from the repository of the F&O Studio plugin for Claude, which builds the `.mcpb`. This repository has no registry step: the VS Code extension isn't a registry package type. PulseMCP and other directories that import the registry pick the listing up from there, and so does a later submission to Anthropic's Claude directory and Smithery (with the same `.mcpb`).
