using Microsoft.Extensions.AI;

namespace AIChat;

/// <summary>
/// A structured hardware or client action emitted by the desktop robot assistant.
/// </summary>
public sealed record RobotAction(string Type, IReadOnlyDictionary<string, string?> Parameters);

/// <summary>
/// A turn-scoped capability plugin providing tools, context budget, and structured reply outputs.
/// </summary>
public interface IChatPlugin
{
    string Name { get; }
    int ContextReserve { get; }
    IList<AITool> Tools();
    string? Fallback => null;
    IReadOnlyList<CatalogImage> Images => [];
    IReadOnlyList<CatalogProduct> Products => [];
    IReadOnlyCollection<CatalogSource> Sources => [];
    IReadOnlyList<RobotAction> Actions => [];
}
