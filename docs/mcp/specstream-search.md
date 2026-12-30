# SpecStream Search MCP

BotSharp can use the [SpecStream](https://specstream.ai) MCP server for web search and page reading. This example uses the existing HTTP MCP integration and needs no new plugin. Unlike a keyless server, SpecStream needs an API key, sent as an `Authorization: Bearer` header.

## Configure a server

The [example configuration](specstream-search.json) uses BotSharp's `MCP` section, `HttpConfig`, and the Streamable HTTP endpoint `https://api.specstream.ai/mcp?tools=search`. The `tools=search` preset limits the server to its search tools: `search_web`, `read_pages`, `list_web_searches` and `get_web_search`. Add its server object to `MCP.McpServerConfigs` in your host's configuration. Keep any existing server entries and client settings. The example's `User-Agent` identifies the caller as BotSharp; update its version when using another BotSharp release.

Create an API key at https://specstream.ai/signup?src=botsharp. `AdditionalHeaders` are sent as written, so do not commit the key in `appsettings.json`. Keep the placeholder in the file and supply the real header from the environment, which ASP.NET Core configuration reads over the JSON files. If the SpecStream entry is the first item in `McpServerConfigs`, on a POSIX shell:

```sh
export SPECSTREAM_API_KEY=your-key
export MCP__McpServerConfigs__0__HttpConfig__AdditionalHeaders__Authorization="Bearer $SPECSTREAM_API_KEY"
```

Change the `0` to the entry's position in the array if other servers come before it. For PowerShell, set `$env:MCP__McpServerConfigs__0__HttpConfig__AdditionalHeaders__Authorization = "Bearer $env:SPECSTREAM_API_KEY"`. A missing or invalid key makes the server answer 401, and BotSharp logs a warning when it loads the client.

For a host that registers MCP directly, load your configuration and call:

```csharp
services.AddBotSharpMCP(configuration);
```

WebStarter already calls `AddBotSharpMCP` in `Program.cs`. Keep `MCP.Enabled` and this server's `Enabled` set to `true` to use it. Setting the server's `Enabled` to `false` prevents connections to that server. The repository's WebStarter configuration and existing provider selections are unchanged by this example.

## Select tools for an agent

Use the MCP server list in BotSharp's UI to select **SpecStream Search**, then enable `search_web` and `read_pages` for the agent. The corresponding agent `mcp_tools` entry is:

```json
{
  "name": "SpecStream Search",
  "server_id": "specstream-search",
  "disabled": false,
  "functions": [
    { "name": "search_web" },
    { "name": "read_pages" }
  ]
}
```

BotSharp's MCP agent hook adds the selected tools to the agent's secondary functions during a conversation, and `McpToolExecutor` returns the server's text content to the conversation.

`search_web` takes a question in `q` and returns sources, each with a URL, title, snippet and publish date. `read_pages` takes a `urls` array and returns the main text of each page. A `search_web` call costs $5 per 1,000 calls and a `read_pages` page $0.80 per 1,000; new accounts start with $2 of credit and no card. Your agent still needs its existing LLM configuration.

## Run the example validation

With the .NET 8 SDK, from the repository root:

```sh
dotnet test tests/BotSharp.Core.UnitTests/BotSharp.Core.UnitTests.csproj \
  --filter FullyQualifiedName~SpecStreamSearchExampleTests
```

The test runs against a local HTTP fixture and sends no external requests or real key. It loads the example JSON through `AddBotSharpMCP`, sets the `Authorization` header through configuration the way the environment variable does, discovers tools through `IMcpService`, loads them through the agent hook, and calls `search_web` and `read_pages` through the executor factory. It checks that every request carries the configured key and the BotSharp `User-Agent`, that disabling the agent's MCP entry removes the tools, and that disabling the server prevents a connection.
