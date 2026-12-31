# ArxivMcp — C# Model Context Protocol Implementation

A complete C# implementation of the **Model Context Protocol (MCP)** featuring:

- **MCP_server** — arXiv research server exposing:
  - Tools: `search_papers`, `extract_info`
  - Resources: `papers://folders` (static), `papers://{topic}` (dynamic)
  - Prompts: `prompt_research_paper` (template with args)
- **MCP_Client** — Multi-server LLM chatbot that:
  - Connects to multiple MCP servers via `server_config.json`
  - Routes tool calls to the correct server (`toolToClient` registry)
  - Sanitizes JSON Schema for LLM compatibility
  - Supports `@resource`, `/prompt`, `/prompts` commands

---

## Solution Structure

```
ArxivMcp.sln
├── MCP_server/
│   ├── ArxivTools.cs          # Tools + Resources + Prompts
│   ├── Program.cs             # Host with .WithToolsFromAssembly(), .WithResourcesFromAssembly(), .WithPromptsFromAssembly()
│   └── MCP_server.csproj
└── MCP_Client/
    ├── MultiServerMcpChatClient.cs  # Core: config loader, registry, sanitizer, chat loop
    ├── McpChatClient.cs             # Legacy single-server client (reference)
    ├── LlmRestClient.cs             # REST wrapper for LLM API
    ├── Program.cs                   # Entry point: loads .env, connects, runs loop
    ├── server_config.json           # Server list (research, filesystem, everything)
    ├── .env                         # LLM_API_KEY
    └── MCP_Client.csproj
```

---

## Quick Start

### Prerequisites
- .NET 10 SDK (`dotnet --version` → `10.0.405+`)
- Node.js + `npx` (for reference servers: `@modelcontextprotocol/server-filesystem`, `@modelcontextprotocol/server-everything`)
- LLM API key

### Build & Run

```bash
cd ~/Projects/ArxivMcp

# 1. Build everything (server in Release for client)
dotnet build -c Release

# 2. Add your API key (gemini) to MCP_Client/.env 
echo 'LLM_API_KEY=YourKeyHere' > MCP_Client/.env

# 3. Run the multi-server chatbot
dotnet run --project MCP_Client
```

### Example Session

```
Query: @folders
# Available Topics
- transformer_interpretability
- llm_reasoning

Query: @llm_reasoning
# Papers on LLM Reasoning
... [detailed paper summaries] ...

Query: /prompts
Available prompts:
  /prompt prompt_research_paper topic, numPapers?

Query: /prompt prompt_research_paper topic=history numPapers=2
Search for 2 academic papers about 'history' using the search_papers tool...
[LLM calls search_papers tool, then synthesizes results]
```

---

## Server Details (`MCP_server`)

| Tool/Resource/Prompt | Type | Description |
|---|---|---|
| `search_papers(topic, maxResults?)` | Tool | Queries arXiv Atom API, saves `papers/{topic}/papers_info.json` |
| `extract_info(paperId)` | Tool | Looks up a saved paper by ID across all topic dirs |
| `papers://folders` | Resource | Static: lists all topic folders under `papers/` |
| `papers://{topic}` | Resource | Dynamic: returns markdown summary of papers for topic |
| `prompt_research_paper(topic, numPapers=5)` | Prompt | Template for structured paper research |

### Server Transport
- **stdio** (JSON-RPC over stdin/stdout)
- Host logging routed to `stderr` so `stdout` stays clean for protocol

### Testing with MCP Inspector
```bash
npx @modelcontextprotocol/inspector /home/hossam/Projects/ArxivMcp/MCP_server/bin/Release/net10.0/MCP_server
# Opens http://localhost:6274
```

---

## Client Details (`MCP_Client`)

### Configuration (`server_config.json`)
```json
{
  "mcpServers": {
    "research": {
      "command": "MCP_server_bin_path",
      "args": []
    },
    "filesystem": {
      "command": "npx",
      "args": ["-y", "@modelcontextprotocol/server-filesystem", "/home/hossam/Projects/ArxivMcp/MCP_Client"]
    },
    "everything": {
      "command": "npx",
      "args": ["-y", "@modelcontextprotocol/server-everything"]
    }
  }
}
```

### Key Classes
| File | Responsibility |
|---|---|
| `MultiServerMcpChatClient` | Config loader, server registry, schema sanitizer, resource/prompt discovery, chat loop |
| `LlmRestClient` | Minimal HTTP client for the LLM REST API |
| `McpChatClient` | Legacy single-server client (kept for reference) |