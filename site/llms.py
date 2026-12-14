# Writes llms.txt and llms-full.txt (https://llmstxt.org) and robots.txt for the root of the GitHub Pages site
# (https://nazmolla.github.io/xpp-vscode/). Called by build.py with the documentation pages it converted, so the files
# follow the wiki, docs/FEATURES.md and server/Resources/Tools.json on every docs build.
import json
import os
import re

PAGES_URL = 'https://nazmolla.github.io/xpp-vscode/'
MARKETPLACE_URL = 'https://marketplace.visualstudio.com/items?itemName=MNazmi.xpp-vscode'
GITHUB_URL = 'https://github.com/nazmolla/xpp-vscode'
BLOB_URL = GITHUB_URL + '/blob/main/'

NAME = 'F&O Studio for VS Code'
SUMMARY = ('F&O Studio is a free VS Code extension (Marketplace ID MNazmi.xpp-vscode) for Dynamics 365 Finance and Operations '
           '(D365FO) X++ development without Visual Studio: Application Explorer, element, form and report designers, X++ code '
           'intelligence, build, deploy, database sync and debugging on unified developer environments (UDE), cloud-hosted and '
           'VHD environments, plus an MCP server with agent tools for GitHub Copilot and Claude that work through the D365FO '
           'metadata API.')
DETAILS = ('Windows only. It uses the same metadata API, compiler (xppc) and scripts as Visual Studio, so projects (.rnrproj, '
           '.axpp) and models open in both. It is an independent project, not affiliated with or endorsed by Microsoft.')
# Sections listed under "Optional" in llms.txt: useful, but secondary for an agent that answers questions about using it.
OPTIONAL = {'Technical', 'Support'}


def first_sentence(text, limit=220):
    text = ' '.join(text.split())
    m = re.search(r'^(.+?[.!?])(?=\s+[A-Z(`]|$)', text)
    sentence = m.group(1) if m else text
    if len(sentence) > limit:
        sentence = sentence[:limit - 3].rsplit(' ', 1)[0] + '...'
    return sentence


def tool_lines(repo):
    with open(os.path.join(repo, 'server', 'Resources', 'Tools.json'), encoding='utf-8') as f:
        tools = json.load(f)['tools']
    return [f'- `{t["name"]}`: {first_sentence(t.get("description", ""))}' for t in tools]


def features_text(repo):
    """docs/FEATURES.md with only the latest "What's new" section, images dropped and links made absolute."""
    with open(os.path.join(repo, 'docs', 'FEATURES.md'), encoding='utf-8') as f:
        text = f.read()
    parts = re.split(r'(?m)^(?=## )', text)
    kept, seen_whats_new = [], False
    for part in parts:
        if part.startswith("## What's new"):
            if seen_whats_new:
                continue
            seen_whats_new = True
        kept.append(part)
    text = ''.join(kept)
    text = re.sub(r'\A# .*\n', '', text)
    text = re.sub(r'(?m)^!\[[^\]]*\]\([^)]*\)\s*\n', '', text)

    def absolute(m):
        label, target = m.group(1), m.group(2)
        if re.match(r'^(https?:|mailto:|#)', target):
            return m.group(0)
        return f'[{label}]({BLOB_URL}docs/{target})'
    text = re.sub(r'(?<!!)\[([^\]]*)\]\(([^)\s]+)\)', absolute, text)
    # One level down: llms-full.txt has its own H1.
    return re.sub(r'(?m)^(#+) ', r'#\1 ', text).strip()


def page_url(docs_url, page):
    return docs_url if page == 'Home' else f'{docs_url}{page}/'


def write(out, repo, docs_url, nav, titles, descriptions):
    os.makedirs(out, exist_ok=True)
    links = [
        f'- [Install from the Visual Studio Marketplace]({MARKETPLACE_URL}): `code --install-extension MNazmi.xpp-vscode`',
        f'- [Source code and issues on GitHub]({GITHUB_URL}): Apache-2.0',
        f'- [Feature reference]({BLOB_URL}docs/FEATURES.md): every feature, requirements, settings and what is new',
        f'- [Documentation home]({docs_url}): every feature, end-to-end scenarios and ALM guidance',
        f'- [Agent tool list (MCP)]({page_url(docs_url, "MCP-Agent-Tools")}): the tools the MCP server gives Copilot and other agents',
        f'- [Full text for LLMs]({PAGES_URL}llms-full.txt): features, agent tools and requirements in one file',
    ]
    lines = [f'# {NAME}', '', f'> {SUMMARY}', '', DETAILS, '', '## Links', '', *links, '']
    optional = []
    for section, pages in nav:
        block = [f'## {section}' if section not in OPTIONAL else f'### {section}', '']
        for page in pages:
            desc = descriptions.get(page)
            block.append(f'- [{titles[page]}]({page_url(docs_url, page)})' + (f': {desc}' if desc else ''))
        block.append('')
        (optional if section in OPTIONAL else lines).extend(block)
    if optional:
        lines += ['## Optional', ''] + optional
    with open(os.path.join(out, 'llms.txt'), 'w', encoding='utf-8', newline='\n') as f:
        f.write('\n'.join(lines).rstrip() + '\n')

    tools = tool_lines(repo)
    full = [
        f'# {NAME}', '', f'> {SUMMARY}', '', DETAILS, '',
        '## Install', '',
        f'- Visual Studio Marketplace: {MARKETPLACE_URL}',
        '- Command line: `code --install-extension MNazmi.xpp-vscode`',
        f'- Documentation: {docs_url}',
        f'- Source code: {GITHUB_URL}',
        '',
        '## Features, requirements and settings', '',
        features_text(repo), '',
        '## Agent tools (MCP server)', '',
        f'The extension registers an MCP server (XppVsCode.Server.exe) in VS Code; the same server runs outside VS Code '
        f'(see {page_url(docs_url, "MCP-Server-Outside-VS-Code")}). Its {len(tools)} tools, one line each '
        '(agents load the full definition with `xpp_get_tool_schema`):', '',
        *tools, '',
    ]
    with open(os.path.join(out, 'llms-full.txt'), 'w', encoding='utf-8', newline='\n') as f:
        f.write('\n'.join(full).rstrip() + '\n')

    with open(os.path.join(out, 'robots.txt'), 'w', encoding='utf-8', newline='\n') as f:
        f.write(f'User-agent: *\nAllow: /\n\nSitemap: {docs_url}sitemap.xml\n')
    return len(tools)
