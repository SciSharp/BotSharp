namespace BotSharp.Plugin.Twilio.Models.Relay;

/// <summary>
/// A hang-up or transfer asked for on a ConversationRelay call, by the model or a flow's own code
/// (<see cref="AgentTurnCallbacks.CarriesOutHandoffs"/>): the session says the line, keeps it in the history as the turn's
/// reply, and once it has played ends with this handoff
/// </summary>
/// <param name="Action">What the session ends with (<see cref="ConversationRelayHandoff"/>)</param>
/// <param name="Line">What the caller hears first: the goodbye, or the line said as the call is put through</param>
/// <param name="TransferTo">For a transfer, the number the call is put through to</param>
public record RelayHandoff(string Action, string Line, string? TransferTo = null);
