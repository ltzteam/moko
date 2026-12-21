namespace Moko.Domain;

public static class DraftText
{
    public static int Utf16Length(string value) => value.Length;

    public static string BuildPublishedBody(DraftContent content) => string.Join('\n', new[]
    {
        content.Body.Trim(),
        string.Join(' ', content.Topics.Select(topic => $"#{topic}")),
    }.Where(part => part.Length > 0));

    public static string SessionTitle(string text)
    {
        var normalized = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= 28 ? normalized : normalized[..28] + "…";
    }
}
