namespace BotSharp.Plugin.Twilio.Models;

/// <summary>
/// A hang-up or transfer on a realtime call, held back until the model has said its last line to the caller
/// </summary>
public class PendingRedirect
{
    public required string CallSid { get; init; }
    public required string Url { get; init; }

    /// <summary>
    /// When the call goes ahead without the line if the model hasn't said it yet. Cleared once all of the line's audio
    /// is out, from then on the call only waits for it to play.
    /// </summary>
    public DateTime? SpeakBy { get; set; }
}
