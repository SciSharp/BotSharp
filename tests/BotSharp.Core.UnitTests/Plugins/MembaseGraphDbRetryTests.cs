using System.Net;
using System.Net.Http;
using System.Threading;
using BotSharp.Abstraction.Graph.Options;
using BotSharp.Plugin.Membase.GraphDb;
using BotSharp.Plugin.Membase.Interfaces;
using BotSharp.Plugin.Membase.Models;
using BotSharp.Plugin.Membase.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Refit;
using Xunit;

namespace BotSharp.Core.UnitTests.Plugins;

/// <summary>
/// Which Membase query failures are retried. A Cypher compile or runtime error is deterministic and is not retried,
/// but Membase reports a failed call to one of its own upstreams under the same "Query Execution Error" title.
/// </summary>
public class MembaseGraphDbRetryTests
{
    private const string UpstreamUnavailable =
        """{"title":"Query Execution Error","status":500,"detail":"Query execution failed: Failed to compile pipeline query: One or more errors occurred. (https://model.example.com/v1/embeddings returned 503 for model text-embedding)"}""";
    private const string CypherSyntaxError =
        """{"title":"Query Execution Error","status":500,"detail":"Query execution failed: Invalid input 'RETURN' at line 3"}""";

    [Fact]
    public async Task Query_execution_error_caused_by_an_unavailable_upstream_is_retried()
    {
        var api = new Mock<IMembaseApi>();
        api.SetupSequence(x => x.CypherQueryAsync(It.IsAny<string>(), It.IsAny<CypherQueryRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(await ServerError(UpstreamUnavailable))
            .ReturnsAsync(new CypherQueryResponse { Columns = ["n"] });

        var result = await Build(api).ExecuteQueryAsync("MATCH (n) RETURN n", new GraphQueryOptions { GraphId = "g" });

        Assert.Equal(["n"], result.Keys);
        api.Verify(x => x.CypherQueryAsync(It.IsAny<string>(), It.IsAny<CypherQueryRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Query_execution_error_from_the_query_itself_is_not_retried()
    {
        var api = new Mock<IMembaseApi>();
        api.Setup(x => x.CypherQueryAsync(It.IsAny<string>(), It.IsAny<CypherQueryRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(await ServerError(CypherSyntaxError));

        await Assert.ThrowsAsync<ApiException>(() => Build(api).ExecuteQueryAsync("MATCH (n RETURN n", new GraphQueryOptions { GraphId = "g" }));

        api.Verify(x => x.CypherQueryAsync(It.IsAny<string>(), It.IsAny<CypherQueryRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Transport_failure_wrapped_by_the_client_is_retried()
    {
        // Newer Refit wraps a dropped connection in ApiRequestException; any wrapper around HttpRequestException counts.
        var api = new Mock<IMembaseApi>();
        api.SetupSequence(x => x.CypherQueryAsync(It.IsAny<string>(), It.IsAny<CypherQueryRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("An error occurred while sending the request.", new HttpRequestException("Connection reset")))
            .ReturnsAsync(new CypherQueryResponse { Columns = ["n"] });

        var result = await Build(api).ExecuteQueryAsync("MATCH (n) RETURN n", new GraphQueryOptions { GraphId = "g" });

        Assert.Equal(["n"], result.Keys);
        api.Verify(x => x.CypherQueryAsync(It.IsAny<string>(), It.IsAny<CypherQueryRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    private static MembaseGraphDb Build(Mock<IMembaseApi> api)
    {
        var services = new ServiceCollection().AddSingleton(new MembaseSettings { TimeoutSecond = 30 }).BuildServiceProvider();
        return new MembaseGraphDb(services, NullLogger<MembaseGraphDb>.Instance, api.Object);
    }

    private static Task<ApiException> ServerError(string content)
        => ApiException.Create(
            new HttpRequestMessage(HttpMethod.Post, "http://membase.test/cypher/execute"),
            HttpMethod.Post,
            new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(content) },
            new RefitSettings());
}
