using System.Net;
using System.Text;
using System.Text.Json;
using BotSharp.Abstraction.Agents.Models;
using BotSharp.Abstraction.Agents.Settings;
using BotSharp.Abstraction.Conversations;
using BotSharp.Abstraction.Infrastructures;
using BotSharp.Abstraction.MCP.Services;
using BotSharp.Abstraction.MessageHub.Models;
using BotSharp.Abstraction.Conversations.Models;
using BotSharp.Core.Infrastructures;
using BotSharp.Core.MCP;
using BotSharp.Core.MCP.Hooks;
using BotSharp.Core.MCP.Managers;
using BotSharp.Core.MCP.Settings;
using BotSharp.Core.MessageHub;
using BotSharp.Core.Routing.Executor;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace BotSharp.Core.UnitTests.MCP;

public class SpecStreamSearchExampleTests
{
    private const string ServerId = "specstream-search";
    private const string AuthorizationKey = "MCP:McpServerConfigs:0:HttpConfig:AdditionalHeaders:Authorization";
    private const string TestAuthorization = "Bearer test-key";

    private static IConfigurationRoot Configuration() => new ConfigurationBuilder()
        .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "specstream-search.json"))
        .Build();

    [Fact]
    public void Configuration_selects_http_with_a_key_placeholder()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddBotSharpMCP(Configuration());
        using var provider = services.BuildServiceProvider();
        var settings = provider.GetRequiredService<McpSettings>();
        Assert.True(settings.Enabled);
        var server = Assert.Single(settings.McpServerConfigs);
        Assert.Equal(ServerId, server.Id);
        Assert.Null(server.StdioConfig);
        Assert.Equal("https://api.specstream.ai/mcp?tools=search", server.HttpConfig!.EndPoint);
        Assert.Equal("Bearer YOUR_SPECSTREAM_API_KEY", server.HttpConfig.AdditionalHeaders!["Authorization"]);
        Assert.Equal("BotSharp/5.2.0", server.HttpConfig.AdditionalHeaders["User-Agent"]);
    }

    [Fact]
    public async Task Configured_key_loads_agent_tools_and_executes_search_and_read()
    {
        // The key comes from host configuration, as an environment variable would supply it.
        // A local HTTP fixture answers every request; nothing reaches the public service.
        var config = Configuration();
        config[AuthorizationKey] = TestAuthorization;
        var services = new ServiceCollection();
        services.AddLogging(x => x.AddConsole());
        services.AddBotSharpMCP(config);
        services.AddSingleton<ICacheService, MemoryCacheService>();
        var state = new Mock<IConversationStateService>();
        var conversation = new Mock<IConversationService>();
        conversation.Setup(x => x.IsConversationMode()).Returns(true);
        conversation.SetupGet(x => x.States).Returns(state.Object);
        services.AddSingleton(conversation.Object);
        services.AddSingleton<MessageHub<HubObserveData<RoleDialogModel>>>();
        services.AddSingleton(new AgentSettings());
        var requests = new List<string>();
        services.AddHttpClient($"mcp:{ServerId}")
            .AddHttpMessageHandler(() => new FixtureHandler(requests));
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var sp = scope.ServiceProvider;
        var server = Assert.Single(sp.GetRequiredService<McpSettings>().McpServerConfigs);

        var options = await sp.GetRequiredService<IMcpService>().GetServerConfigsAsync();
        Assert.Contains("search_web", Assert.Single(options).Tools);
        Assert.Contains("read_pages", Assert.Single(options).Tools);
        var agent = new Agent
        {
            McpTools = [new McpTool("SpecStream Search", ServerId, functions:
                [new McpFunction("search_web"), new McpFunction("read_pages")])]
        };
        var hook = new McpToolAgentHook(sp, sp.GetRequiredService<AgentSettings>());
        await hook.OnAgentMcpToolLoaded(agent);
        Assert.Contains(agent.SecondaryFunctions, x => x.Name == "search_web");
        Assert.Contains(agent.SecondaryFunctions, x => x.Name == "read_pages");
        Assert.DoesNotContain(agent.SecondaryFunctions, x => x.Name == "list_web_searches");

        var factory = new FunctionExecutorFactory(sp);
        var search = new RoleDialogModel
        {
            FunctionName = "search_web",
            FunctionArgs = JsonSerializer.Serialize(new { q = "What is .NET? Microsoft official introduction" })
        };
        var searchExecutor = Assert.IsType<McpToolExecutor>(factory.Create(search.FunctionName, agent));
        Assert.True(await searchExecutor.ExecuteAsync(search), search.Content);
        Assert.Contains("https://learn.microsoft.com", search.Content);

        var read = new RoleDialogModel
        {
            FunctionName = "read_pages",
            FunctionArgs = JsonSerializer.Serialize(new
            {
                urls = new[] { "https://learn.microsoft.com/en-us/dotnet/core/introduction" }
            })
        };
        var readExecutor = Assert.IsType<McpToolExecutor>(factory.Create(read.FunctionName, agent));
        Assert.True(await readExecutor.ExecuteAsync(read), read.Content);
        Assert.Contains(".NET", read.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(requests, x => x == "tools/list");
        Assert.Contains(requests, x => x == "tools/call:search_web");
        Assert.Contains(requests, x => x == "tools/call:read_pages");

        agent.McpTools[0].Disabled = true;
        agent.SecondaryFunctions.Clear();
        var count = requests.Count;
        await hook.OnAgentMcpToolLoaded(agent);
        Assert.Empty(agent.SecondaryFunctions);
        Assert.Equal(count, requests.Count);
        server.Enabled = false;
        Assert.Null(await sp.GetRequiredService<McpClientManager>().GetMcpClientAsync(ServerId));
        Assert.Equal(count, requests.Count);
    }

    private sealed class FixtureHandler(List<string> requests) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://api.specstream.ai/mcp?tools=search", request.RequestUri!.ToString());
            Assert.Equal(TestAuthorization, request.Headers.Authorization?.ToString());
            Assert.Contains("BotSharp/5.2.0", request.Headers.UserAgent.ToString());
            if (request.Method != HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);

            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var rpc = json.RootElement;
            var method = rpc.GetProperty("method").GetString();
            var tool = method == "tools/call" ? rpc.GetProperty("params").GetProperty("name").GetString() : null;
            if (tool != null)
            {
                var args = rpc.GetProperty("params").GetProperty("arguments");
                if (tool == "search_web")
                    Assert.False(string.IsNullOrWhiteSpace(args.GetProperty("q").GetString()));
                else
                    Assert.Equal(JsonValueKind.Array, args.GetProperty("urls").ValueKind);
            }
            requests.Add(tool == null ? method! : $"{method}:{tool}");
            if (!rpc.TryGetProperty("id", out var id)) return new HttpResponseMessage(HttpStatusCode.Accepted);
            object result = method switch
            {
                "initialize" => new { protocolVersion = "2025-03-26", capabilities = new { tools = new { } }, serverInfo = new { name = "Local search fixture", version = "1.0.0" } },
                "tools/list" => new { tools = new[] { Tool("search_web"), Tool("read_pages"), Tool("list_web_searches"), Tool("get_web_search") } },
                "tools/call" => new { content = new[] { new { type = "text", text = ".NET is a free, cross-platform developer platform. Source: https://learn.microsoft.com/en-us/dotnet/core/introduction" } }, isError = false },
                _ => throw new InvalidOperationException("Unexpected RPC method: " + method)
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }), Encoding.UTF8, "application/json")
            };
        }

        private static object Tool(string name) => new
        {
            name,
            description = "Local fixture for " + name,
            inputSchema = new { type = "object", properties = new { }, required = Array.Empty<string>() }
        };
    }
}
