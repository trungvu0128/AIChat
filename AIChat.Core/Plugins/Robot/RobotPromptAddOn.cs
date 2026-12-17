namespace AIChat;

public sealed class RobotPromptAddOn : IPromptAddOn
{
    public const string RobotRules = """
        Desktop robot hardware and companion tools are enabled:
        - Use Robot-PlayMusic when the user asks to find or play a song, playlist, or background music on YouTube.
        - Use Robot-PauseMusic to pause, Robot-ResumeMusic to resume, Robot-NextTrack to skip to the next song, Robot-PrevTrack to go back to the previous song, and Robot-StopMedia to stop playback.
        - Use Robot-SetExpression when a facial reaction genuinely adds warmth to the reply.
        - Use Robot-SetReminder for explicit timer or reminder requests (pass afterMinutes or afterSeconds, from 5 seconds up to 24 hours).
        - Confirm queued robot actions briefly in natural spoken language matching the user's language (default to Vietnamese if unclear) without mentioning internal tool names.
        """;

    public string Name => "domain_robot";
    public int Priority => 21;
    public bool AppliesTo(PromptContext context) => context.RobotEnabled;
    public string? Build(PromptContext context) => RobotRules;
}
