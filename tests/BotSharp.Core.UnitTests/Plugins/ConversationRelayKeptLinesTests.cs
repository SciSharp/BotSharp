using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using BotSharp.Abstraction.Agents.Enums;
using BotSharp.Abstraction.Conversations;
using BotSharp.Abstraction.Conversations.Models;
using BotSharp.Plugin.Twilio.Models;
using BotSharp.Plugin.Twilio.Models.Relay;
using BotSharp.Plugin.Twilio.Services;
using BotSharp.Plugin.Twilio.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace BotSharp.Core.UnitTests.Plugins;

/// <summary>
/// A ConversationRelay session keeps every line it says on its own in the conversation history, labeled with what it
/// was, so the history shows what the caller heard: the apology of a failed turn and the fillers said before it, idle
/// prompts and their goodbye, and a line said again after a cut-in. A line that never went out is not kept, a turn's
/// fillers are kept only once, and the lines said as the session hangs up play to the end.
/// </summary>
public class ConversationRelayKeptLinesTests
{
    private const string AgentId = "relay-agent";
    private const string Filler = "One moment.";
    private const string Apology = "Sorry, we hit a snag.";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task A_failed_turn_keeps_its_fillers_then_the_apology()
    {
        var call = Call.Start(Settings(), async (self, callbacks) =>
        {
            await WaitUntil(() => self.Socket.SentTexts().Contains(Filler));
            throw new InvalidOperationException("The model is down.");
        });

        await WaitUntil(() => call.Kept.Count == 2);
        await call.HangUpAsync();

        Assert.Equal(new[] { Filler, Apology }, call.Kept.Select(line => line.Text));
        Assert.Equal(new[] { ConversationRelayLabels.Filler, ConversationRelayLabels.Apology }, call.Kept.Select(line => line.Label));
        Assert.True(call.Kept.First().SaidUtc <= call.Kept.Last().SaidUtc);
        Assert.Equal(new[] { Filler, Apology }, call.Socket.SentTexts());
        Assert.True(call.Socket.SentEnd);
        // The call ends after the apology: the caller can't cut it off, a filler is left to the call's setting
        Assert.Equal(new bool?[] { null, false }, call.Socket.SentInterruptible());
    }

    [Fact]
    public async Task A_timed_out_turn_that_finally_replies_keeps_no_filler_again_and_its_reply_as_never_said()
    {
        var lateTake = new TaskCompletionSource<List<(string Text, DateTime SaidUtc)>>();
        string? stored = null;
        var call = Call.Start(Settings(relay => relay.AiResponseTimeoutSeconds = 1), async (self, callbacks) =>
        {
            await WaitUntil(() => self.Socket.SentTexts().Contains(Filler));
            await WaitUntil(() => self.Kept.Count == 2);
            // Where TwilioConversationProcessor takes them, and asks what to store, as it stores the reply
            stored = callbacks.RewriteReply!("Here you go.");
            lateTake.SetResult(callbacks.TakeFillers());
            return new AssistantMessage { Content = "Here you go." };
        });

        await WaitUntil(() => call.Kept.Count == 2);
        Assert.Empty(await lateTake.Task.WaitAsync(Patience));
        await call.HangUpAsync();

        Assert.Equal(new[] { Filler, Apology }, call.Kept.Select(line => line.Text));
        Assert.DoesNotContain("Here you go.", call.Socket.SentTexts());
        Assert.Equal("[the call ended before this was said; the caller did not hear: \"Here you go.\"]", stored);
    }

    [Fact]
    public async Task A_reply_that_comes_back_after_the_caller_hung_up_is_kept_as_never_said()
    {
        const string reply = "Could you tell me what's broken?";
        var started = new TaskCompletionSource();
        var hungUp = new TaskCompletionSource();
        string? stored = null;
        var call = Call.Start(Settings(relay => relay.ResponseWatchdogIntervals = []), async (self, callbacks) =>
        {
            started.SetResult();
            await hungUp.Task;
            stored = callbacks.RewriteReply!(reply);
            return new AssistantMessage { Content = reply };
        });

        await started.Task.WaitAsync(Patience);
        call.Socket.Close();
        // The session marks the call ended as soon as it reads the close
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        hungUp.SetResult();
        await call.Run.WaitAsync(Patience);

        Assert.Equal($"[the call ended before this was said; the caller did not hear: \"{reply}\"]", stored);
        Assert.Empty(call.Socket.SentTexts());
    }

    [Fact]
    public async Task Fillers_a_turn_kept_with_its_reply_are_not_kept_again()
    {
        List<(string Text, DateTime SaidUtc)>? taken = null;
        string? stored = null;
        var call = Call.Start(Settings(), async (self, callbacks) =>
        {
            await WaitUntil(() => self.Socket.SentTexts().Contains(Filler));
            taken = callbacks.TakeFillers();
            stored = callbacks.RewriteReply!("Your request is in.");
            return new AssistantMessage { Content = "Your request is in." };
        });

        await WaitUntil(() => call.Socket.SentTexts().Contains("Your request is in."));
        await call.HangUpAsync();

        Assert.Equal(new[] { Filler }, taken!.Select(line => line.Text));
        Assert.Empty(call.Kept);
        // A reply said while the call is on is stored as it is
        Assert.Equal("Your request is in.", stored);
    }

    [Fact]
    public async Task A_turn_that_stored_no_reply_leaves_its_fillers_to_the_session()
    {
        var call = Call.Start(Settings(), async (self, callbacks) =>
        {
            await WaitUntil(() => self.Socket.SentTexts().Contains(Filler));
            return null;
        });

        await WaitUntil(() => call.Kept.Count == 1);
        await call.HangUpAsync();

        Assert.Equal(new[] { (Filler, ConversationRelayLabels.Filler) }, call.Kept.Select(line => (line.Text, line.Label)));
    }

    [Fact]
    public async Task A_turn_failing_after_the_caller_hung_up_keeps_its_fillers_but_no_apology()
    {
        var fail = new TaskCompletionSource();
        var call = Call.Start(Settings(), async (self, callbacks) =>
        {
            await WaitUntil(() => self.Socket.SentTexts().Contains(Filler));
            await fail.Task;
            throw new InvalidOperationException("The model is down.");
        });

        await WaitUntil(() => call.Socket.SentTexts().Contains(Filler));
        call.Socket.Close();
        // The session marks the call ended as soon as it reads the close
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        fail.SetResult();
        await call.Run.WaitAsync(Patience);

        Assert.Equal(new[] { Filler }, call.Kept.Select(line => line.Text));
        Assert.DoesNotContain(Apology, call.Socket.SentTexts());
    }

    [Fact]
    public async Task A_line_that_cannot_be_kept_does_not_stop_the_hang_up()
    {
        var call = Call.Start(Settings(), (_, _) => throw new InvalidOperationException("The model is down."),
            keep: (_, _, _) => throw new InvalidOperationException("The storage is down."));

        await WaitUntil(() => call.Socket.SentEnd);
        await call.HangUpAsync();

        Assert.Equal(new[] { Apology }, call.Socket.SentTexts());
    }

    [Fact]
    public async Task Idle_prompts_and_the_goodbye_are_kept_as_said()
    {
        var call = Call.Start(Settings(relay =>
            {
                relay.ResponseWatchdogIntervals = [];
                relay.IdleAsksAgain = true;
                relay.IdleTimeouts = [0.1];
                relay.MaxIdlePrompts = 2;
            }),
            (_, _) => Task.FromResult<AssistantMessage?>(new AssistantMessage { Content = "Which unit?" }));

        await WaitUntil(() => call.Socket.SentEnd);
        await WaitUntil(() => call.Kept.Count == 3);
        await call.HangUpAsync();

        // The reply is the turn's to keep; the prompts are kept with their text, not their names
        Assert.Equal(new[] { "Pardon? Which unit?", "Hello?", "Bye now." }, call.Kept.Select(line => line.Text));
        Assert.Equal(new[] { ConversationRelayLabels.IdlePrompt, ConversationRelayLabels.IdlePrompt, ConversationRelayLabels.IdleGoodbye },
            call.Kept.Select(line => line.Label));
        Assert.Equal(new[] { "Which unit?", "Pardon? Which unit?", "Hello?", "Bye now." }, call.Socket.SentTexts());
        // A prompt waits for the caller to speak, so they can cut it off; the goodbye plays to the end
        Assert.Equal(new bool?[] { null, null, null, false }, call.Socket.SentInterruptible());
    }

    [Fact]
    public async Task A_say_it_again_prompt_is_kept_with_its_text()
    {
        var call = Call.Start(Settings(relay =>
            {
                relay.ResponseWatchdogIntervals = [];
                relay.IdleTimeouts = [0.1];
                relay.MaxIdlePrompts = 1;
            }),
            (_, _) => Task.FromResult<AssistantMessage?>(null));

        await WaitUntil(() => call.Socket.SentEnd);
        await call.HangUpAsync();

        // Without IdleAsksAgain the hang-up says nothing
        Assert.Equal(new[] { ("Say that again?", ConversationRelayLabels.IdlePrompt) }, call.Kept.Select(line => (line.Text, line.Label)));
        Assert.Equal(new[] { "Say that again?" }, call.Socket.SentTexts());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_caller_who_has_said_nothing_yet_is_asked_if_they_are_there_not_to_say_it_again(bool asksAgain)
    {
        var call = Call.Start(Settings(relay =>
            {
                relay.ResponseWatchdogIntervals = [];
                relay.IdleAsksAgain = asksAgain;
                relay.IdleTimeouts = [0.1];
                relay.MaxIdlePrompts = 1;
            }),
            (_, _) => Task.FromResult<AssistantMessage?>(null), prompt: null);

        await WaitUntil(() => call.Socket.SentEnd);
        await call.HangUpAsync();

        Assert.Equal(new[] { ("Hello?", ConversationRelayLabels.IdlePrompt) }, call.Kept.Select(line => (line.Text, line.Label)).Take(1));
        Assert.Equal("Hello?", call.Socket.SentTexts()[0]);
    }

    [Fact]
    public async Task A_line_said_again_after_a_cut_in_is_kept()
    {
        const string line = "Is the address right?";
        var call = Call.Start(Settings(relay =>
            {
                relay.ResponseWatchdogIntervals = [];
                relay.ResumeAfterCutInSeconds = 0.2;
            }),
            (_, _) => Task.FromResult<AssistantMessage?>(new AssistantMessage { Content = line }));

        await WaitUntil(() => call.Socket.SentTexts().Contains(line));
        call.Socket.Receive(new { type = "interrupt", utteranceUntilInterrupt = "Is the", durationUntilInterruptMs = "400" });

        await WaitUntil(() => call.Kept.Count == 1);
        await call.HangUpAsync();

        Assert.Equal(new[] { (line, ConversationRelayLabels.SaidAgain) }, call.Kept.Select(kept => (kept.Text, kept.Label)));
        Assert.Equal(new[] { line, line }, call.Socket.SentTexts());
        Assert.Equal(new bool?[] { null, null }, call.Socket.SentInterruptible());
    }

    // A hang-up or transfer the session carries out (AgentTurnCallbacks.CarriesOutHandoffs): its line is the reply, said
    // whole in the call's voice, and the call ends once it has played

    [Fact]
    public async Task The_session_carries_out_every_turn_s_hang_up_or_transfer_itself()
    {
        bool? carries = null;
        var call = Call.Start(Settings(relay => relay.ResponseWatchdogIntervals = []), (_, callbacks) =>
        {
            carries = callbacks.CarriesOutHandoffs;
            return Task.FromResult<AssistantMessage?>(new AssistantMessage { Content = "Sure." });
        });

        await WaitUntil(() => carries != null);
        await call.HangUpAsync();

        // No setting turns it off: a flow that hangs up in its own code gets the same as the model
        Assert.True(carries);
    }

    [Fact]
    public async Task A_hang_up_line_is_said_whole_then_the_call_hangs_up()
    {
        const string goodbye = "Thanks for your time. Goodbye!";
        string? stored = null;
        var call = Call.Start(Settings(relay => relay.ResponseWatchdogIntervals = []), (_, callbacks) =>
        {
            callbacks.HandoffPending = () => true;
            stored = callbacks.RewriteReply!(goodbye);
            return Task.FromResult<AssistantMessage?>(new AssistantMessage
            {
                Content = goodbye, ConversationEnd = true, KeepUninterrupted = true
            });
        });

        await WaitUntil(() => call.Socket.SentEnd);
        await call.HangUpAsync();

        Assert.Equal(goodbye, stored);
        Assert.Equal(new[] { goodbye }, call.Socket.SentTexts());
        Assert.Equal(new bool?[] { false }, call.Socket.SentInterruptible());
        Assert.Equal(ConversationRelayHandoff.HangUp, call.Socket.SentHandoff()!.Value.GetProperty("action").GetString());
        Assert.False(call.Socket.SentHandoff()!.Value.TryGetProperty("transferTo", out _));
        Assert.Empty(call.Kept);
    }

    [Theory]
    [InlineData("+15550142")]
    // The CSR line the action callback falls back to
    [InlineData(null)]
    public async Task A_transfer_line_is_said_then_the_call_is_put_through(string? transferTo)
    {
        const string line = "Let me connect you with our office.";
        var call = Call.Start(Settings(relay => relay.ResponseWatchdogIntervals = []), (_, _) =>
            Task.FromResult<AssistantMessage?>(new AssistantMessage
            {
                Content = line, HumanIntervationNeeded = true, TransferTo = transferTo, KeepUninterrupted = true
            }));

        await WaitUntil(() => call.Socket.SentEnd);
        await call.HangUpAsync();

        Assert.Equal(new[] { line }, call.Socket.SentTexts());
        var handoff = call.Socket.SentHandoff()!.Value;
        Assert.Equal(ConversationRelayHandoff.Transfer, handoff.GetProperty("action").GetString());
        Assert.Equal(transferTo, handoff.TryGetProperty("transferTo", out var to) ? to.GetString() : null);
    }

    [Fact]
    public async Task A_hang_up_line_is_said_and_kept_as_said_though_the_caller_went_on_talking()
    {
        const string goodbye = "Have a good day. Goodbye!";
        string? marked = null;
        string? stored = null;
        var call = Call.Start(Settings(relay =>
            {
                relay.ResponseWatchdogIntervals = [];
                relay.StreamReplies = true;
            }),
            async (self, callbacks) =>
            {
                self.Socket.Receive(new { type = "prompt", voicePrompt = "Oh and one more thing", last = true });
                // The prompt is read on the socket's loop: this turn's reply is dropped, unless a handoff is under way
                await WaitUntil(() => callbacks.RewriteReply!(goodbye) != goodbye);
                marked = callbacks.RewriteReply!(goodbye);
                callbacks.HandoffPending = () => true;
                stored = callbacks.RewriteReply!(goodbye);
                return new AssistantMessage { Content = goodbye, ConversationEnd = true, KeepUninterrupted = true };
            });

        await WaitUntil(() => call.Socket.SentEnd);
        await call.HangUpAsync();

        Assert.StartsWith("[the caller went on talking", marked);
        Assert.Equal(goodbye, stored);
        Assert.Equal(new[] { goodbye }, call.Socket.SentTexts());
    }

    [Fact]
    public async Task Once_a_handoff_is_under_way_the_line_streams_on_though_the_caller_talks()
    {
        const string goodbye = "Thanks for calling. Goodbye!";
        var call = Call.Start(Settings(relay =>
            {
                relay.ResponseWatchdogIntervals = [];
                relay.StreamReplies = true;
            }),
            async (self, callbacks) =>
            {
                // As TwilioConversationProcessor does once the hang-up tool has run: the model's next reply is the line
                callbacks.HandoffPending = () => true;
                callbacks.KeepUninterrupted = () => true;
                await callbacks.OnStreamText!("Thanks for calling. ");
                self.Socket.Receive(new { type = "prompt", voicePrompt = "Wait, one more thing", last = true });
                await Task.Delay(TimeSpan.FromMilliseconds(200));
                await callbacks.OnStreamText!("Goodbye!");
                return new AssistantMessage { Content = goodbye, ConversationEnd = true, KeepUninterrupted = true };
            });

        await WaitUntil(() => call.Socket.SentEnd);
        await call.HangUpAsync();

        // Not superseded, not dropped, not said twice
        Assert.Equal(new[] { "Thanks for calling. ", "Goodbye!" }, call.Socket.SentTexts().Where(text => text.Length > 0));
        Assert.All(call.Socket.SentInterruptible(), interruptible => Assert.False(interruptible));
    }

    [Fact]
    public async Task A_hang_up_line_the_call_ended_before_is_kept_as_never_said_though_the_turn_streamed()
    {
        const string goodbye = "Goodbye!";
        var hungUp = new TaskCompletionSource();
        string? stored = null;
        var call = Call.Start(Settings(relay =>
            {
                relay.ResponseWatchdogIntervals = [];
                relay.StreamReplies = true;
            }),
            async (_, callbacks) =>
            {
                // What the model wrote before it called the tool went out
                await callbacks.OnStreamText!("Okay. ");
                await hungUp.Task;
                callbacks.HandoffPending = () => true;
                stored = callbacks.RewriteReply!(goodbye);
                return new AssistantMessage { Content = goodbye, ConversationEnd = true };
            });

        await WaitUntil(() => call.Socket.SentTexts().Count == 1);
        call.Socket.Close();
        // The session marks the call ended as soon as it reads the close
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        hungUp.SetResult();
        await call.Run.WaitAsync(Patience);

        Assert.Equal($"[the call ended before this was said; the caller did not hear: \"{goodbye}\"]", stored);
        Assert.DoesNotContain(goodbye, call.Socket.SentTexts());
    }

    // What the voice says (ITwilioSpeechHook): the voice's words go out, the session keeps the model's

    [Fact]
    public async Task A_streamed_reply_is_said_the_way_the_voice_reads_it_a_clause_at_a_time()
    {
        var call = Call.Start(Settings(relay =>
            {
                relay.ResponseWatchdogIntervals = [];
                relay.StreamReplies = true;
            }),
            async (_, callbacks) =>
            {
                // The number comes in pieces: it is held until its clause ends
                await callbacks.OnStreamText!("Your work order B166");
                await callbacks.OnStreamText!("49128. Anything");
                await callbacks.OnStreamText!(" else?");
                return new AssistantMessage { Content = "Your work order B16649128. Anything else?" };
            },
            formatSpeech: SpokenForm);

        await WaitUntil(() => call.Socket.SentLast);
        await call.HangUpAsync();

        Assert.Equal(new[] { "Your work order B 1 6 6 4 9 1 2 8.", " Anything else?" }, call.Socket.SentTexts());
    }

    [Theory]
    // A decimal point is no end of a clause
    [InlineData(new[] { "It is 3.", "5 miles away." }, new[] { "IT IS 3.5 MILES AWAY." })]
    // A line break is one
    [InlineData(new[] { "First line\nSec", "ond" }, new[] { "FIRST LINE\n", "SECOND" })]
    public async Task A_streamed_reply_is_held_to_the_end_of_a_clause(string[] tokens, string[] said)
    {
        var call = Call.Start(Settings(relay =>
            {
                relay.ResponseWatchdogIntervals = [];
                relay.StreamReplies = true;
            }),
            async (_, callbacks) =>
            {
                foreach (var token in tokens)
                {
                    await callbacks.OnStreamText!(token);
                }
                return new AssistantMessage { Content = string.Concat(tokens) };
            },
            formatSpeech: text => text.ToUpperInvariant());

        await WaitUntil(() => call.Socket.SentLast);
        await call.HangUpAsync();

        Assert.Equal(said, call.Socket.SentTexts());
    }

    [Fact]
    public async Task A_streamed_reply_goes_out_as_it_comes_when_the_agent_has_no_speech_hook()
    {
        var call = Call.Start(Settings(relay =>
            {
                relay.ResponseWatchdogIntervals = [];
                relay.StreamReplies = true;
            }),
            async (_, callbacks) =>
            {
                await callbacks.OnStreamText!("Your work order B166");
                await callbacks.OnStreamText!("49128.");
                return new AssistantMessage { Content = "Your work order B16649128." };
            });

        await WaitUntil(() => call.Socket.SentLast);
        await call.HangUpAsync();

        Assert.Equal(new[] { "Your work order B166", "49128." }, call.Socket.SentTexts());
    }

    [Fact]
    public async Task No_filler_goes_out_while_the_first_clause_of_the_reply_is_held()
    {
        // The response watchdog says a filler after 0.2 s of silence
        var call = Call.Start(Settings(relay => relay.StreamReplies = true),
            async (_, callbacks) =>
            {
                await callbacks.OnStreamText!("Your work order B166");
                // Long past the watchdog's interval: the reply is on its way, held for the end of its clause
                await Task.Delay(TimeSpan.FromMilliseconds(600));
                await callbacks.OnStreamText!("49128.");
                return new AssistantMessage { Content = "Your work order B16649128." };
            },
            formatSpeech: SpokenForm);

        await WaitUntil(() => call.Socket.SentLast);
        await call.HangUpAsync();

        Assert.Equal(new[] { "Your work order B 1 6 6 4 9 1 2 8." }, call.Socket.SentTexts());
    }

    [Fact]
    public async Task A_streamed_question_asked_again_is_said_the_way_the_voice_reads_it()
    {
        var call = Call.Start(Settings(relay =>
            {
                relay.ResponseWatchdogIntervals = [];
                relay.StreamReplies = true;
                relay.IdleAsksAgain = true;
                relay.IdleTimeouts = [0.1];
                relay.MaxIdlePrompts = 1;
            }),
            async (_, callbacks) =>
            {
                await callbacks.OnStreamText!("Is it 12 Main Ln?");
                return new AssistantMessage { Content = "Is it 12 Main Ln?" };
            },
            formatSpeech: SpokenForm);

        await WaitUntil(() => call.Socket.SentEnd);
        await call.HangUpAsync();

        Assert.Equal(new[] { "Is it 12 Main Lane?", "Pardon? Is it 12 Main Lane?" }, call.Socket.SentTexts().Take(2));
    }

    // Twilio says what played in the voice's words, the history keeps the model's
    [Theory]
    // Cut in before the first word the voice says differently: the cut is where Twilio says
    [InlineData("Your work", "Your work", "order B16649128. Anything else?")]
    // Cut in on that word: it isn't taken as heard
    [InlineData("Your work order B 1 6", "Your work order", "B16649128. Anything else?")]
    // All that went out played
    [InlineData("Your work order B 1 6 6 4 9 1 2 8.", "Your work order B16649128.", "Anything else?")]
    public async Task A_reply_said_differently_by_the_voice_is_marked_where_the_caller_cut_in(string heard, string keptHeard,
        string keptUnheard)
    {
        const string reply = "Your work order B16649128. Anything else?";
        string? stored = null;
        var call = Call.Start(Settings(relay =>
            {
                relay.ResponseWatchdogIntervals = [];
                relay.StreamReplies = true;
            }),
            async (self, callbacks) =>
            {
                await callbacks.OnStreamText!("Your work order B16649128. ");
                self.Socket.Receive(new
                {
                    type = "interrupt", utteranceUntilInterrupt = heard, durationUntilInterruptMs = "900"
                });
                // The interrupt is read on the socket's loop
                await WaitUntil(() => callbacks.RewriteReply!(reply) != reply);
                stored = callbacks.RewriteReply!(reply);
                return new AssistantMessage { Content = reply };
            },
            formatSpeech: SpokenForm);

        await WaitUntil(() => stored != null);
        await call.HangUpAsync();

        Assert.Equal(new[] { "Your work order B 1 6 6 4 9 1 2 8." }, call.Socket.SentTexts());
        Assert.Equal(ConversationRelayCutIn.Mark(keptHeard, keptUnheard), stored);
    }

    [Fact]
    public async Task An_answer_to_a_question_heard_as_the_voice_said_it_is_not_dropped_as_a_tail()
    {
        const string question = "Is it 12 Main Ln, Atlanta?";
        // The rest is never sent: the caller cut in while the model still wrote it
        const string reply = question + " Or another address?";
        var turns = 0;
        var call = Call.Start(Settings(relay =>
            {
                relay.ResponseWatchdogIntervals = [];
                relay.StreamReplies = true;
                relay.DropBackchannelTails = true;
            }),
            async (self, callbacks) =>
            {
                if (Interlocked.Increment(ref turns) > 1)
                {
                    return null;
                }
                await callbacks.OnStreamText!(question + " ");
                // Five words of it played before the caller cut in
                self.Socket.Receive(new
                {
                    type = "interrupt", utteranceUntilInterrupt = "Is it 12 Main Lane,", durationUntilInterruptMs = "900"
                });
                await WaitUntil(() => callbacks.RewriteReply!(reply) != reply);
                return new AssistantMessage { Content = reply };
            },
            formatSpeech: SpokenForm);

        await WaitUntil(() => call.Socket.SentLast);
        // Within a second of the question going out: a tail, unless the caller heard some of it
        call.Socket.Receive(new { type = "prompt", voicePrompt = "Yes.", last = true });

        await WaitUntil(() => Volatile.Read(ref turns) == 2);
        await call.HangUpAsync();
    }

    private const string HeldQuestion = "Is the crack near the hinge side or the handle side?";

    // A hold long enough that a slow test machine can't pass for one: a reply that goes out at once does so well inside it
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(3);

    /// <param name="fillers">Keeps the watchdog's filler (0.2 s), so the turn says something before its reply</param>
    private static TwilioSetting HoldingSettings(bool fillers = false) => Settings(relay =>
    {
        if (!fillers)
        {
            relay.ResponseWatchdogIntervals = [];
        }
        relay.StreamReplies = true;
        relay.HoldReplyWhileCallerTalksSeconds = Hold.TotalSeconds;
        relay.MaxReplyHoldSeconds = 8;
    });

    // Stage call c0268b1f: Twilio ended the caller's turn at a breath, and they went on talking while it ran
    [Fact]
    public async Task A_reply_ready_while_the_caller_goes_on_talking_is_dropped_once_they_finish_and_marked_never_said()
    {
        var turns = 0;
        AgentTurnCallbacks? next = null;
        var call = Call.Start(HoldingSettings(), async (self, callbacks) =>
        {
            if (Interlocked.Increment(ref turns) > 1)
            {
                next = callbacks;
                return null;
            }
            self.Socket.Receive(new { type = "prompt", voicePrompt = "There's a crack", last = false });
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            return new AssistantMessage { Content = HeldQuestion };
        }, prompt: "It still opens and closes normally.");

        await Task.Delay(TimeSpan.FromMilliseconds(600));
        call.Socket.Receive(new { type = "prompt", voicePrompt = "There's a crack down the front.", last = true });
        await WaitUntil(() => next != null);
        await call.HangUpAsync();

        Assert.DoesNotContain(HeldQuestion, call.Socket.SentTexts());
        Assert.True(next!.LastReplyCutOff);
        Assert.Equal(HeldQuestion, next.LastReplyLine);
        Assert.Equal(string.Empty, next.LastReplyHeard);
        Assert.True(next.LastReplyNeverSaid);
    }

    [Fact]
    public async Task A_reply_held_while_the_caller_talks_goes_out_once_they_are_quiet()
    {
        var replied = DateTime.MaxValue;
        var call = Call.Start(HoldingSettings(), async (self, callbacks) =>
        {
            self.Socket.Receive(new { type = "prompt", voicePrompt = "Uh", last = false });
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            replied = DateTime.UtcNow;
            return new AssistantMessage { Content = HeldQuestion };
        });

        await WaitUntil(() => call.Socket.SentTexts().Contains(HeldQuestion));
        var waited = DateTime.UtcNow - replied;
        await call.HangUpAsync();

        // Quiet for the hold since the partial words, which came 0.2 s before the reply was ready
        Assert.True(waited >= Hold - TimeSpan.FromSeconds(1), $"Went out {waited.TotalSeconds:0.00} s after the reply was ready.");
    }

    [Fact]
    public async Task A_reply_goes_out_at_once_when_the_caller_said_nothing_since_the_turn_started()
    {
        var replied = DateTime.MaxValue;
        var call = Call.Start(HoldingSettings(), (self, callbacks) =>
        {
            replied = DateTime.UtcNow;
            return Task.FromResult<AssistantMessage?>(new AssistantMessage { Content = HeldQuestion });
        });

        await WaitUntil(() => call.Socket.SentTexts().Contains(HeldQuestion));
        var waited = DateTime.UtcNow - replied;
        await call.HangUpAsync();

        Assert.True(waited < Hold / 2, $"Went out {waited.TotalSeconds:0.00} s after the reply was ready.");
    }

    // PR 1532 review: "Okay." said to a filler while a slow turn ran is answered after the reply, which is not dropped
    [Fact]
    public async Task Words_the_caller_finished_before_the_reply_was_ready_are_answered_after_it()
    {
        var turns = 0;
        AgentTurnCallbacks? next = null;
        var call = Call.Start(HoldingSettings(fillers: true), async (self, callbacks) =>
        {
            if (Interlocked.Increment(ref turns) > 1)
            {
                next = callbacks;
                return null;
            }
            await WaitUntil(() => self.Socket.SentTexts().Contains(Filler));
            self.Socket.Receive(new { type = "prompt", voicePrompt = "Okay", last = false });
            self.Socket.Receive(new { type = "prompt", voicePrompt = "Okay.", last = true });
            await Task.Delay(TimeSpan.FromMilliseconds(300));
            return new AssistantMessage { Content = HeldQuestion };
        });

        await WaitUntil(() => next != null);
        await call.HangUpAsync();

        Assert.Contains(HeldQuestion, call.Socket.SentTexts());
        Assert.False(next!.LastReplyNeverSaid);
    }

    // PR 1532 review: what a tool did can't be taken back, so its reply is said once the caller finishes, not dropped
    [Fact]
    public async Task A_held_reply_after_a_tool_call_goes_out_once_the_caller_finishes()
    {
        var turns = 0;
        var call = Call.Start(HoldingSettings(), async (self, callbacks) =>
        {
            if (Interlocked.Increment(ref turns) > 1)
            {
                return null;
            }
            await callbacks.OnStreamEndedWithToolCall!();
            self.Socket.Receive(new { type = "prompt", voicePrompt = "There's a crack", last = false });
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            return new AssistantMessage { Content = HeldQuestion };
        });

        await Task.Delay(TimeSpan.FromMilliseconds(600));
        Assert.DoesNotContain(HeldQuestion, call.Socket.SentTexts());
        var finished = DateTime.UtcNow;
        call.Socket.Receive(new { type = "prompt", voicePrompt = "There's a crack down the front.", last = true });
        await WaitUntil(() => call.Socket.SentTexts().Contains(HeldQuestion));
        var waited = DateTime.UtcNow - finished;
        await WaitUntil(() => Volatile.Read(ref turns) == 2);
        await call.HangUpAsync();

        Assert.True(waited < Hold / 2, $"Went out {waited.TotalSeconds:0.00} s after the caller finished.");
    }

    // PR 1532 review: the hold covers replies handed back whole; a streamed reply goes out as it streams
    [Fact]
    public async Task A_streamed_reply_is_not_held()
    {
        var call = Call.Start(HoldingSettings(), async (self, callbacks) =>
        {
            self.Socket.Receive(new { type = "prompt", voicePrompt = "There's a crack", last = false });
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            await callbacks.OnStreamText!(HeldQuestion);
            return new AssistantMessage { Content = HeldQuestion };
        });

        var started = DateTime.UtcNow;
        await WaitUntil(() => call.Socket.SentTexts().Contains(HeldQuestion));
        var waited = DateTime.UtcNow - started;
        await call.HangUpAsync();

        Assert.True(waited < Hold, $"Went out {waited.TotalSeconds:0.00} s after the turn started.");
    }

    // PR 1532 review: Twilio's clientSpeaking is voice activity, which noise sets off too
    [Fact]
    public async Task Voice_activity_without_words_does_not_hold_a_reply()
    {
        var replied = DateTime.MaxValue;
        var call = Call.Start(HoldingSettings(), async (self, callbacks) =>
        {
            self.Socket.Receive(new { type = "info", name = "clientSpeaking", value = "on" });
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            replied = DateTime.UtcNow;
            return new AssistantMessage { Content = HeldQuestion };
        });

        await WaitUntil(() => call.Socket.SentTexts().Contains(HeldQuestion));
        var waited = DateTime.UtcNow - replied;
        await call.HangUpAsync();

        Assert.True(waited < Hold / 2, $"Went out {waited.TotalSeconds:0.00} s after the reply was ready.");
    }

    [Fact]
    public async Task A_line_Twilio_drops_as_it_comes_while_the_caller_talks_is_marked_never_said_not_cut_into()
    {
        var turns = 0;
        AgentTurnCallbacks? next = null;
        var call = Call.Start(HoldingSettings(), (self, callbacks) =>
        {
            if (Interlocked.Increment(ref turns) > 1)
            {
                next = callbacks;
                return Task.FromResult<AssistantMessage?>(null);
            }
            return Task.FromResult<AssistantMessage?>(new AssistantMessage { Content = HeldQuestion });
        });

        await WaitUntil(() => call.Socket.SentTexts().Contains(HeldQuestion));
        call.Socket.Receive(new { type = "info", name = "clientSpeaking", value = "on" });
        call.Socket.Receive(new { type = "interrupt", utteranceUntilInterrupt = "", durationUntilInterruptMs = "0" });
        call.Socket.Receive(new { type = "prompt", voicePrompt = "There's a crack down the front.", last = true });
        await WaitUntil(() => next != null);
        await call.HangUpAsync();

        Assert.True(next!.LastReplyCutOff);
        Assert.Equal(HeldQuestion, next.LastReplyLine);
        Assert.Equal(string.Empty, next.LastReplyHeard);
        Assert.True(next.LastReplyNeverSaid);
    }

    // PR 1532 review: a stale clientSpeaking "on" (its "off" lost) is no sign the caller talked over the line
    [Fact]
    public async Task A_line_stopped_before_it_played_long_after_the_caller_last_talked_is_cut_into_not_never_said()
    {
        var turns = 0;
        AgentTurnCallbacks? next = null;
        var call = Call.Start(HoldingSettings(), async (self, callbacks) =>
        {
            if (Interlocked.Increment(ref turns) > 1)
            {
                next = callbacks;
                return null;
            }
            self.Socket.Receive(new { type = "info", name = "clientSpeaking", value = "on" });
            // The "on" comes more than the hold (3 s) before the line goes out: no talk over the line
            await Task.Delay(Hold + TimeSpan.FromSeconds(0.5));
            return new AssistantMessage { Content = HeldQuestion };
        });

        await WaitUntil(() => call.Socket.SentTexts().Contains(HeldQuestion));
        // Past CallerSpeakingStale (5 s) since the "on", which no "off" followed
        await Task.Delay(TimeSpan.FromSeconds(2));
        call.Socket.Receive(new { type = "interrupt", utteranceUntilInterrupt = "", durationUntilInterruptMs = "0" });
        call.Socket.Receive(new { type = "prompt", voicePrompt = "There's a crack down the front.", last = true });
        await WaitUntil(() => next != null);
        await call.HangUpAsync();

        Assert.True(next!.LastReplyCutOff);
        Assert.Equal(HeldQuestion, next.LastReplyLine);
        Assert.False(next.LastReplyNeverSaid);
    }

    // PR 1532 review: no next turn is left to mark a reply the caller hung up on while it was held
    [Fact]
    public async Task A_reply_held_when_the_caller_hangs_up_is_not_said_and_marked_never_said()
    {
        var call = Call.Start(HoldingSettings(), async (self, callbacks) =>
        {
            self.Socket.Receive(new { type = "prompt", voicePrompt = "There's a crack", last = false });
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            return new AssistantMessage { Content = HeldQuestion };
        });

        await Task.Delay(TimeSpan.FromMilliseconds(600));
        await call.HangUpAsync();

        Assert.DoesNotContain(HeldQuestion, call.Socket.SentTexts());
        Assert.Equal([HeldQuestion], call.NeverSaid);
    }

    // PR 1532 review: the caller finishes their words and hangs up at once; the dropped reply is marked never said
    // whether the next turn got to start or not
    [Fact]
    public async Task A_reply_dropped_as_the_caller_hangs_up_is_marked_never_said()
    {
        var turns = 0;
        AgentTurnCallbacks? next = null;
        var call = Call.Start(HoldingSettings(), async (self, callbacks) =>
        {
            if (Interlocked.Increment(ref turns) > 1)
            {
                next = callbacks;
                return null;
            }
            self.Socket.Receive(new { type = "prompt", voicePrompt = "There's a crack", last = false });
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            return new AssistantMessage { Content = HeldQuestion };
        });

        await Task.Delay(TimeSpan.FromMilliseconds(600));
        call.Socket.Receive(new { type = "prompt", voicePrompt = "There's a crack down the front.", last = true });
        await call.HangUpAsync();

        Assert.DoesNotContain(HeldQuestion, call.Socket.SentTexts());
        Assert.True(call.NeverSaid.Contains(HeldQuestion) || next?.LastReplyNeverSaid == true);
    }

    [Fact]
    public void A_stored_reply_is_marked_never_said_once()
    {
        var marked = ConversationRelayCutIn.MarkStoredNeverSaid("Got it. " + HeldQuestion, HeldQuestion);

        Assert.Equal($"Got it. [the caller went on talking before this was said; they did not hear: \"{HeldQuestion}\"]", marked);
        Assert.Null(ConversationRelayCutIn.MarkStoredNeverSaid(marked!, HeldQuestion));
        Assert.Null(ConversationRelayCutIn.MarkStoredNeverSaid("Something else.", HeldQuestion));
        Assert.Null(ConversationRelayCutIn.MarkStored(marked!, HeldQuestion, string.Empty));
    }

    // Idempotent, as a speech hook must be
    private static string SpokenForm(string text) =>
        Regex.Replace(text.Replace("B16649128", "B 1 6 6 4 9 1 2 8"), @"\bLn\b", "Lane");

    [Fact]
    public async Task Kept_lines_are_the_agent_s_out_of_its_context_at_the_time_they_were_said()
    {
        var stored = new List<RoleDialogModel>();
        var storage = new Mock<IConversationStorage>();
        storage.Setup(s => s.Append("conv-1", It.IsAny<IEnumerable<RoleDialogModel>>()))
            .Callback<string, IEnumerable<RoleDialogModel>>((_, dialogs) => stored.AddRange(dialogs))
            .Returns(Task.CompletedTask);
        var sp = new ServiceCollection().AddLogging().AddSingleton(storage.Object).BuildServiceProvider();
        var said = new DateTime(2026, 11, 13, 1, 31, 0, DateTimeKind.Utc);

        await TwilioConversationProcessor.KeepSaidLines(sp, AgentId, "conv-1", messageId: null,
            ConversationRelayLabels.IdlePrompt, [("Hello?", said), ("Say that again?", said.AddSeconds(2))]);
        await TwilioConversationProcessor.KeepSaidLines(sp, AgentId, "conv-1", messageId: "msg-1",
            ConversationRelayLabels.Filler, [(Filler, said)]);

        Assert.Equal(new[] { "Hello?", "Say that again?", Filler }, stored.Select(d => d.Content));
        Assert.Equal(new[] { ConversationRelayLabels.IdlePrompt, ConversationRelayLabels.IdlePrompt, ConversationRelayLabels.Filler },
            stored.Select(d => d.MessageLabel));
        Assert.All(stored, d =>
        {
            Assert.Equal(AgentRole.Assistant, d.Role);
            Assert.True(d.ExcludeFromContext);
            Assert.Equal(AgentId, d.CurrentAgentId);
        });
        Assert.Equal(new[] { said, said.AddSeconds(2), said }, stored.Select(d => d.CreatedAt));
        // A line of the session's own is a message of its own; a filler goes with the caller message it was said for
        Assert.NotEqual(stored[0].MessageId, stored[1].MessageId);
        Assert.Equal("msg-1", stored[2].MessageId);
    }

    [Fact]
    public async Task A_storage_failure_loses_only_the_record()
    {
        var storage = new Mock<IConversationStorage>();
        storage.Setup(s => s.Append(It.IsAny<string>(), It.IsAny<IEnumerable<RoleDialogModel>>()))
            .ThrowsAsync(new InvalidOperationException("The storage is down."));
        var sp = new ServiceCollection().AddLogging().AddSingleton(storage.Object).BuildServiceProvider();

        await TwilioConversationProcessor.KeepSaidLines(sp, AgentId, "conv-1", messageId: null, ConversationRelayLabels.Apology,
            [(Apology, DateTime.UtcNow)]);

        storage.Verify(s => s.Append("conv-1", It.IsAny<IEnumerable<RoleDialogModel>>()), Times.Once);
    }

    private static TwilioSetting Settings(Action<ConversationRelaySetting>? configure = null)
    {
        var relay = new ConversationRelaySetting
        {
            Enabled = true,
            ResponseWatchdogIntervals = [0.2],
            ResponseWatchdogAgentIds = [AgentId],
            ResponseWatchdogPrompts = ["hold-on-1"]
        };
        configure?.Invoke(relay);
        return new TwilioSetting
        {
            PromptTexts = new Dictionary<string, string>
            {
                ["hold-on-1"] = Filler,
                ["error"] = Apology,
                ["say-it-again-question"] = "Pardon? {0}",
                ["still-there"] = "Hello?",
                ["idle-goodbye"] = "Bye now.",
                ["say-it-again-1"] = "Say that again?",
                ["say-it-again-2"] = "Say that again?",
                ["say-it-again-3"] = "Say that again?",
                ["say-it-again-4"] = "Say that again?"
            },
            ConversationRelay = relay
        };
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var giveUp = DateTime.UtcNow + Patience;
        while (!condition())
        {
            if (DateTime.UtcNow > giveUp)
            {
                throw new TimeoutException("The call never got there.");
            }
            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }
    }

    /// <summary>
    /// A call on a session, with the lines it kept
    /// </summary>
    private sealed class Call
    {
        public FakeWebSocket Socket { get; } = new();
        public ConcurrentQueue<(string Text, string Label, DateTime SaidUtc)> Kept { get; } = new();
        // The replies the session marked as never said once the call ended
        public ConcurrentQueue<string> NeverSaid { get; } = new();
        public Task Run { get; private set; } = Task.CompletedTask;

        /// <param name="prompt">What the caller says first; null says nothing</param>
        public static Call Start(TwilioSetting settings, Func<Call, AgentTurnCallbacks, Task<AssistantMessage?>> turn,
            Func<string, string, DateTime, Task>? keep = null, string? prompt = "My sink is leaking",
            Func<string, string>? formatSpeech = null)
        {
            var call = new Call();
            var session = new ConversationRelaySession(call.Socket, AgentId, "conv-1", settings,
                (_, callbacks) => turn(call, callbacks), NullLogger.Instance,
                keep ?? ((text, label, saidUtc) =>
                {
                    call.Kept.Enqueue((text, label, saidUtc));
                    return Task.CompletedTask;
                }),
                formatSpeech: formatSpeech,
                markNeverSaid: line =>
                {
                    call.NeverSaid.Enqueue(line);
                    return Task.CompletedTask;
                });
            call.Run = session.RunAsync(CancellationToken.None);
            call.Socket.Receive(new { type = "setup", callSid = "CA1", from = "+15550100", to = "+15550199", direction = "inbound" });
            if (prompt != null)
            {
                call.Socket.Receive(new { type = "prompt", voicePrompt = prompt, last = true });
            }
            return call;
        }

        public async Task HangUpAsync()
        {
            Socket.Close();
            await Run.WaitAsync(Patience);
        }
    }

    private sealed class FakeWebSocket : WebSocket
    {
        private readonly Channel<byte[]?> _incoming = Channel.CreateUnbounded<byte[]?>();
        private readonly ConcurrentQueue<string> _sent = new();
        private WebSocketState _state = WebSocketState.Open;

        public void Receive(object message) => _incoming.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(message));

        public void Close() => _incoming.Writer.TryWrite(null);

        /// <summary>
        /// The text said, in order: each text frame's token, without the empty ones that close a streamed utterance
        /// </summary>
        public List<string> SentTexts()
        {
            return TextFrames().Select(frame => frame.GetProperty("token").GetString()!).ToList();
        }

        /// <summary>
        /// Each text said's interruptible flag, in order: null when the frame leaves it to the call's setting
        /// </summary>
        public List<bool?> SentInterruptible()
        {
            return TextFrames()
                .Select(frame => frame.TryGetProperty("interruptible", out var flag) ? flag.GetBoolean() : (bool?)null)
                .ToList();
        }

        private IEnumerable<JsonElement> TextFrames()
        {
            return Frames()
                .Where(frame => frame.GetProperty("type").GetString() == "text")
                .Where(frame => !string.IsNullOrEmpty(frame.GetProperty("token").GetString()));
        }

        public bool SentEnd => Frames().Any(frame => frame.GetProperty("type").GetString() == "end");

        /// <summary>
        /// The handoff data of the end frame, for the action callback; null when the session has not ended the call
        /// </summary>
        public JsonElement? SentHandoff()
        {
            var end = Frames().FirstOrDefault(frame => frame.GetProperty("type").GetString() == "end");
            return end.ValueKind == JsonValueKind.Undefined
                ? null
                : JsonDocument.Parse(end.GetProperty("handoffData").GetString()!).RootElement;
        }

        /// <summary>
        /// A streamed utterance was closed (its last frame went out)
        /// </summary>
        public bool SentLast => Frames().Any(frame => frame.GetProperty("type").GetString() == "text"
            && frame.TryGetProperty("last", out var last) && last.GetBoolean());

        private IEnumerable<JsonElement> Frames() => _sent.Select(json => JsonDocument.Parse(json).RootElement);

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var data = await _incoming.Reader.ReadAsync(cancellationToken);
            if (data == null)
            {
                _state = WebSocketState.CloseReceived;
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }
            data.CopyTo(buffer.Array!, buffer.Offset);
            return new WebSocketReceiveResult(data.Length, WebSocketMessageType.Text, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
            CancellationToken cancellationToken)
        {
            _sent.Enqueue(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override WebSocketCloseStatus? CloseStatus => _state == WebSocketState.Closed ? WebSocketCloseStatus.NormalClosure : null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() { }
    }
}
