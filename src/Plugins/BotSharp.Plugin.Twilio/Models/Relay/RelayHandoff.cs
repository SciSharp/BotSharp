namespace BotSharp.Plugin.Twilio.Models.Relay;

/// <summary>
/// A hang-up or transfer asked for on a ConversationRelay call, by the model or a flow's own code
/// (<see cref="AgentTurnCallbacks.CarriesOutHandoffs"/>): the turn's reply is its line, which the session says and keeps in
/// the history, and once it has played the session ends with this handoff
/// </summary>
/// <param name="Action">What the session ends with (<see cref="ConversationRelayHandoff"/>)</param>
/// <param name="TransferTo">For a transfer, the number the call is put through to</param>
public record RelayHandoff(string Action, string? TransferTo = null);
