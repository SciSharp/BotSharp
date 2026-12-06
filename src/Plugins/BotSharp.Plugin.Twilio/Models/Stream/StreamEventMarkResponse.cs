using BotSharp.Plugin.Twilio.Models.Stream;
using System.Text.Json.Serialization;

/// <summary>
/// Sent back by Twilio once the audio before a mark we sent has played, or at once when that audio is cleared
/// </summary>
public class StreamEventMarkResponse : StreamEventResponse
{
    [JsonPropertyName("mark")]
    public StreamEventMarkBody Body { get; set; }
}

public class StreamEventMarkBody
{
    [JsonPropertyName("name")]
    public string Name { get; set; }
}
