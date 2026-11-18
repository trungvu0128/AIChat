namespace AIChat;

internal static class CatalogQueryImage
{
    private const int MaxBytes = 4 * 1024 * 1024;

    public static bool IsValid(string dataUrl)
    {
        int separator = dataUrl.IndexOf(',');
        if (separator is < 0 or > 24 || dataUrl.Length - separator - 1 > ((MaxBytes + 2) / 3) * 4)
        {
            return false;
        }

        string header = dataUrl[..separator];
        if (header is not ("data:image/png;base64" or "data:image/jpeg;base64" or "data:image/webp;base64"))
        {
            return false;
        }

        int encodedLength = dataUrl.Length - separator - 1;
        var bytes = new byte[Math.Min(MaxBytes, (encodedLength / 4) * 3)];
        if (!Convert.TryFromBase64Chars(dataUrl.AsSpan(separator + 1), bytes, out int length))
        {
            return false;
        }

        ReadOnlySpan<byte> data = bytes.AsSpan(0, length);
        return header switch
        {
            "data:image/png;base64" => data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            "data:image/jpeg;base64" => data.StartsWith(new byte[] { 255, 216, 255 }),
            "data:image/webp;base64" => data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8),
            _ => false
        };
    }
}
