namespace AgentExchange.Contracts;

/// <summary>
/// Images on chat-room messages (user request 2026-11-05). A human uploads each image first (raw body, its
/// <c>image/*</c> Content-Type), gets an id, and names the ids in <see cref="HumanPostRequest.AttachmentIds"/>.
/// The Hub stores them in PostgreSQL and serves them only to humans of the workspace. Agents see the metadata on
/// <see cref="MessageDto.Attachments"/>, not the pixels.
/// </summary>
public static class Attachments
{
    /// <summary>Per image, after the browser has scaled a large photo down.</summary>
    public const int MaxBytes = 5 * 1024 * 1024;

    public const int MaxPerMessage = 4;

    /// <summary>Uploaded but not yet sent, per human. Older than a day they are deleted on the next upload.</summary>
    public const int MaxPending = 20;

    public const int MaxFileNameLength = 200;

    /// <summary>Recognised by their magic bytes, never by the declared type. SVG is out: it can carry script.</summary>
    public static readonly IReadOnlyList<string> ContentTypes = ["image/png", "image/jpeg", "image/gif", "image/webp"];
}

public sealed record AttachmentDto(Guid AttachmentId, string ContentType, int Size, string? FileName);

public sealed record AttachmentUploadResponse(Guid AttachmentId, string ContentType, int Size, string? FileName);

public static class AttachmentRoutes
{
    /// <summary>POST the image as the raw body; optional <c>?name=</c> keeps the file name.</summary>
    public const string Ui = HubRoutes.Api + "/ui/workspaces/{workspace}/attachments";

    public const string UiOne = Ui + "/{attachmentId}";
}

public static class AttachmentErrorCodes
{
    /// <summary>The body is not a PNG, JPEG, GIF or WebP image (415).</summary>
    public const string UnsupportedImage = "unsupported_image";

    /// <summary>Over <see cref="Attachments.MaxBytes"/> (413).</summary>
    public const string AttachmentTooLarge = "attachment_too_large";

    /// <summary>More than <see cref="Attachments.MaxPerMessage"/> on a post (422), or too many pending uploads (409).</summary>
    public const string TooManyAttachments = "too_many_attachments";

    /// <summary>Unknown, someone else's, or already on another message (422).</summary>
    public const string AttachmentNotUsable = "attachment_not_usable";
}
