namespace AIChat;

/// <summary>
/// Isolated execution pipelines for sales assistant, desktop robot companion, and general Studio chat.
/// </summary>
public enum ChatPipeline
{
    Sales,
    Robot,
    General
}

/// <summary>
/// Resolves the active chat pipeline cleanly from request flags and catalog state.
/// </summary>
public static class PipelineResolver
{
    public static ChatPipeline Resolve(bool useRobot, bool useCatalog, bool hasCatalog, string? siteKey)
    {
        if (useRobot) return ChatPipeline.Robot;
        if (useCatalog && (hasCatalog || !string.IsNullOrWhiteSpace(siteKey)))
            return ChatPipeline.Sales;
        return ChatPipeline.General;
    }
}
