using BotSharp.Abstraction.Functions.Models;
using BotSharp.Abstraction.Utilities;
using Xunit;

namespace BotSharp.Core.UnitTests.Infrastructures;

/// <summary>
/// JsonContent pulls a JSON object out of an LLM reply. It used to find it by matching braces only, which does not
/// know about strings: a "{" or "}" inside a value cut the object short, and the router failed the turn with
/// "Expected end of string, but instead reached end of data".
/// </summary>
public class JsonContentTests
{
    [Fact]
    public void A_closing_brace_inside_a_value_keeps_the_whole_object()
    {
        const string args = """{"content":"Bye :} talk soon","conversation_end":true}""";

        Assert.Equal(args, args.JsonContent());
        var inst = args.JsonContent<FunctionCallFromLlm>();
        Assert.True(inst!.ConversationEnd);
    }

    [Fact]
    public void An_opening_brace_inside_a_value_keeps_the_whole_object()
    {
        const string args = """{"function":"route_to_agent","next_action_agent":"WO Creator","next_action_reason":"user typed {"}""";

        var inst = args.JsonContent<FunctionCallFromLlm>();

        Assert.Equal("WO Creator", inst!.AgentName);
        Assert.Equal("user typed {", inst.NextActionReason);
    }

    [Fact]
    public void Surrounding_whitespace_is_dropped()
    {
        Assert.Equal("""{"a":1}""", "\n  {\"a\":1}  \n".JsonContent());
    }

    [Fact]
    public void An_object_inside_prose_or_a_code_fence_is_still_found()
    {
        Assert.Equal("""{"a":1}""", "Here you go:\n```json\n{\"a\":1}\n```".JsonContent());
    }

    [Fact]
    public void Text_without_an_object_is_an_empty_object()
    {
        Assert.Equal("{}", "no json here".JsonContent());
    }

    [Fact]
    public void A_top_level_array_is_not_taken_as_a_whole()
    {
        // Only a whole object is taken as is; an array falls through to the old search for the first object.
        Assert.Equal("""{"a":1}""", """[{"a":1},{"b":2}]""".JsonContent());
    }
}
