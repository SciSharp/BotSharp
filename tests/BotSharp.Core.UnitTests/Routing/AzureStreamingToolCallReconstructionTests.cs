using OpenAI.Chat;
using Xunit;
using ChatCompletionProvider = BotSharp.Plugin.AzureOpenAI.Providers.Chat.ChatCompletionProvider;

namespace BotSharp.Core.UnitTests.Routing;

/// <summary>
/// The Azure OpenAI counterpart of <see cref="StreamingToolCallReconstructionTests"/>.
/// </summary>
public class AzureStreamingToolCallReconstructionTests
{
    private static StreamingChatToolCallUpdate Update(int index = 0, string? id = null, string? name = null, string? args = null)
        => OpenAIChatModelFactory.StreamingChatToolCallUpdate(
            index: index,
            toolCallId: id!,
            kind: ChatToolCallKind.Function,
            functionName: name!,
            functionArgumentsUpdate: args != null ? BinaryData.FromString(args) : null!);

    [Fact]
    public void Reconstruct_KeepsTwoCallsArgumentsApart()
    {
        var calls = ChatCompletionProvider.ReconstructToolCalls(
        [
            Update(id: "call_1", name: "get_weather", args: "{\"city\":"),
            Update(1, id: "call_2", name: "get_time", args: "{\"zone\":"),
            Update(args: "\"Chicago\"}"),
            Update(1, args: "\"CST\"}")
        ]);

        Assert.Collection(calls,
            call =>
            {
                Assert.Equal("call_1", call.Id);
                Assert.Equal("get_weather", call.FunctionName);
                Assert.Equal("{\"city\":\"Chicago\"}", call.FunctionArgs);
            },
            call =>
            {
                Assert.Equal("call_2", call.Id);
                Assert.Equal("get_time", call.FunctionName);
                Assert.Equal("{\"zone\":\"CST\"}", call.FunctionArgs);
            });
    }

    [Fact]
    public void Reconstruct_KeepsEarlierArgumentsWhenTheIdArrivesLater()
    {
        var calls = ChatCompletionProvider.ReconstructToolCalls(
        [
            Update(args: "{\"city\":"),
            Update(1, id: "call_2", name: "get_time", args: "{}"),
            Update(id: "call_1", name: "get_weather", args: "\"Chicago\"}")
        ]);

        Assert.Equal(2, calls.Count);
        Assert.Equal("call_1", calls[0].Id);
        Assert.Equal("get_weather", calls[0].FunctionName);
        Assert.Equal("{\"city\":\"Chicago\"}", calls[0].FunctionArgs);
        Assert.Equal("call_2", calls[1].Id);
        Assert.Equal("{}", calls[1].FunctionArgs);
    }
}
