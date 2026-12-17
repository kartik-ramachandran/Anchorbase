# Anchorbase for VS Code

Work with an Anchorbase project without leaving the editor.

- **Project sidebar** (the anchor in the activity bar): tables and their fields (vector fields marked), gold tables, changes waiting for approval, and the newest audit entries.
- **Rows**: click a table to open its newest rows as JSON.
- **SQL on silver**: write read-only SQL in a `.sql` file, then run it with the play button or Ctrl+Enter (the selection, or the whole file). Results open beside the editor.
- **Search by meaning**: on tables with a vector field, search with words and open any hit.
- **Gold**: open a gold table, or check it against the audit chain.
- **Approvals**: approve or reject agents' proposed changes from the sidebar (needs a key that may approve).
- **Verify the audit chain**, and **open the studio** in the browser.
- **Connect VS Code agents (MCP)**: writes `.vscode/mcp.json` so Copilot and other agents in VS Code can use the project's tools (query, semantic search, gold, propose changes) under a key's grants. The key is asked for when an agent first connects and kept by VS Code, never written to the file. Use an agent key: its changes wait for a person's approval.

## Connect

Run **Anchorbase: Connect to a project** and give the deployment's address (default `http://localhost:5310`) and a project key. The key is kept in VS Code's secret storage. If the project lives in another region, the extension offers to switch to that region's address.

## Build and run

```powershell
cd tools/vscode
npm install
npm run compile      # or: npm run watch
```

Press F5 in this folder to start a VS Code window with the extension loaded. To install it in your own VS Code:

```powershell
npm run package      # makes anchorbase-0.1.0.vsix
code --install-extension anchorbase-0.1.0.vsix
```
