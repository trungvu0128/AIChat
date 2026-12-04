using Microsoft.Extensions.AI;

namespace AIChat;

public sealed record ChatImageReference(string? CatalogUrl, string? Thumbnail, int? MessageIndex)
{
    public ReferencedImage? Resolve(CatalogItem[] catalog)
    {
        if (CatalogUrl is { Length: > 0 and <= 4096 }
            && catalog.FirstOrDefault(item => item.ImageUrl == CatalogUrl) is { } item)
        {
            string source = CatalogSearch.ImageSource(CatalogUrl)!;
            AIContent content = source.StartsWith("data:", StringComparison.Ordinal)
                ? new DataContent(source) : new UriContent(source, "image/*");
            return new(content, $"Previously displayed catalog image: {item.Title}. {item.Text}", source);
        }
        if (Thumbnail is { Length: <= 512_000 } && CatalogQueryImage.IsValid(Thumbnail))
            return new(new DataContent(Thumbnail), "Image pasted by the user in an earlier turn.", Thumbnail);
        return null;
    }
}

public sealed record ReferencedImage(AIContent Content, string Description, string Source)
{
    public const int ContextReserve = 1_024;

    public ChatMessage Attach(PreparedChat prepared, ChatMessage[] turns, ChatOptions options, bool current,
        int? messageIndex, bool vision, Func<string, Task>? onStatus = null)
    {
        ChatMessage owner;
        if (current) owner = prepared.Messages[^1];
        else if (messageIndex is int i && i >= prepared.SkippedMessages && i < turns.Length - 1
            && turns[i].Role == ChatRole.User) owner = turns[i];
        else
        {
            // A gallery image or an image from summarized history still belongs to an earlier turn.
            owner = new(ChatRole.User, string.Empty);
            int position = messageIndex is int index && index >= prepared.SkippedMessages && index < turns.Length - 1
                ? prepared.Messages.IndexOf(turns[index]) + 1 : prepared.Messages.IndexOf(turns[prepared.SkippedMessages]);
            prepared.Messages.Insert(position, owner);
        }
        owner.Contents.Add(new TextContent(Description));
        if (!vision) owner.Contents.Add(new TextContent("Image pixels unavailable for visual description."));
        else if (current) owner.Contents.Add(Content);
        else
        {
            // The SDK retains the conversation messages across tool iterations. Reveal pixels
            // on the original turn only when the model needs them for the current question.
            options.Tools ??= [];
            options.Tools.Add(AIFunctionFactory.Create(async () =>
            {
                if (onStatus is not null) await onStatus("Đang xem lại hình ảnh trước đó…");
                if (!owner.Contents.Contains(Content)) owner.Contents.Add(Content);
                return "The earlier image is now attached at its original conversation position.";
            }, "ViewPreviousImage", "Inspect pixels from the earlier conversation image when the current request refers to its appearance."));
        }
        return owner;
    }
}
