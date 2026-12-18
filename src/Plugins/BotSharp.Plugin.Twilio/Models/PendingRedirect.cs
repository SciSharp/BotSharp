namespace BotSharp.Plugin.Twilio.Models;

/// <summary>
/// A hang-up or transfer on a realtime call, held back until the model has said its last line to the caller
/// </summary>
public class PendingRedirect
{
    /// <summary>
    /// How long the call waits for the line's audio, before it starts and between its parts
    /// </summary>
    public static readonly TimeSpan SpeakTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The name of the mark sent after the line: Twilio returns it once the line has played
    /// </summary>
    public const string Mark = "redirect";

    public required string CallSid { get; init; }
    public required string Url { get; init; }

    /// <summary>
    /// When the call goes ahead without the rest of the line. Pushed back by each part of the line's audio, and cleared
    /// once all of it is out, from then on the call only waits for it to play.
    /// </summary>
    public DateTime? SpeakBy { get; set; }
}
