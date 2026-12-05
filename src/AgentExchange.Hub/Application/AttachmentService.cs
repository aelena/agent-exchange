using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>
/// Images on chat-room messages (<see cref="Attachments"/>, PROTOCOL §9). Upload, link to a post inside the post's
/// transaction, and serve to the humans of the workspace. The bytes live in PostgreSQL, so backups carry them.
/// </summary>
public sealed class AttachmentService(HubDbContext db, TimeProvider clock)
{
    /// <summary>Uploaded but never sent: deleted on the uploader's next upload after this long.</summary>
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromHours(24);

    public async Task<AttachmentUploadResponse> UploadAsync(SessionContext ctx, string? contentType, long? contentLength, Stream body, string? fileName, CancellationToken ct)
    {
        if (contentType is null || !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProblemException(StatusCodes.Status415UnsupportedMediaType, M3ErrorCodes.UnsupportedMediaType,
                "Send the image itself as the request body, with its image/* Content-Type.");
        }

        if (contentLength > Attachments.MaxBytes)
        {
            throw TooLarge(contentLength.Value);
        }

        var data = await ReadCappedAsync(body, ct);
        if (data.Length == 0)
        {
            throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed, "The image is empty.");
        }

        var type = Sniff(data)
            ?? throw new ProblemException(StatusCodes.Status415UnsupportedMediaType, AttachmentErrorCodes.UnsupportedImage,
                "Only PNG, JPEG, GIF and WebP images can be attached.");

        var now = clock.GetDbNow();
        var expired = now - PendingLifetime;
        await db.MessageAttachments
            .Where(a => a.UploaderAgentPk == ctx.AgentPk && a.MessageId == null && a.CreatedAt < expired)
            .ExecuteDeleteAsync(ct);
        var pending = await db.MessageAttachments.CountAsync(a => a.UploaderAgentPk == ctx.AgentPk && a.MessageId == null, ct);
        if (pending >= Attachments.MaxPending)
        {
            throw new ProblemException(StatusCodes.Status409Conflict, AttachmentErrorCodes.TooManyAttachments,
                $"{pending} images are uploaded but not sent yet; send or drop them first (unsent ones expire after a day).");
        }

        var attachment = new MessageAttachment
        {
            Id = Guid.CreateVersion7(),
            WorkspaceId = ctx.WorkspaceId,
            UploaderAgentPk = ctx.AgentPk,
            ContentType = type,
            Size = data.Length,
            FileName = CleanFileName(fileName),
            Data = data,
            CreatedAt = now,
        };
        db.MessageAttachments.Add(attachment);
        await db.SaveChangesAsync(ct);
        return new AttachmentUploadResponse(attachment.Id, attachment.ContentType, attachment.Size, attachment.FileName);
    }

    /// <summary>
    /// The image for a human of the workspace: any image on a message, or the caller's own upload that is not sent yet.
    /// 404 otherwise, so ids from other workspaces reveal nothing.
    /// </summary>
    public async Task<(string ContentType, byte[] Data)> GetAsync(SessionContext ctx, Guid attachmentId, CancellationToken ct)
    {
        var found = await db.MessageAttachments.AsNoTracking()
            .Where(a => a.Id == attachmentId && a.WorkspaceId == ctx.WorkspaceId && (a.MessageId != null || a.UploaderAgentPk == ctx.AgentPk))
            .Select(a => new { a.ContentType, a.Data })
            .SingleOrDefaultAsync(ct)
            ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Attachment '{attachmentId}' not found.");
        return (found.ContentType, found.Data);
    }

    /// <summary>Distinct ids in order; at most <see cref="Attachments.MaxPerMessage"/>.</summary>
    public static List<Guid> Normalize(IReadOnlyList<Guid>? ids)
    {
        var list = (ids ?? []).Distinct().ToList();
        if (list.Count > Attachments.MaxPerMessage)
        {
            throw new ProblemException(StatusCodes.Status422UnprocessableEntity, AttachmentErrorCodes.TooManyAttachments,
                $"{list.Count} images on one message; the limit is {Attachments.MaxPerMessage}.");
        }

        return list;
    }

    /// <summary>
    /// Attach the caller's pending uploads to a message. Runs inside the message's transaction
    /// (<see cref="MessagingService.SendAsync"/>), so either both commit or neither does.
    /// </summary>
    public async Task LinkAsync(SessionContext ctx, IReadOnlyList<Guid> ids, Guid messageId, CancellationToken ct)
    {
        // The message row must exist before the foreign key can point at it; the transaction is still open.
        await db.SaveChangesAsync(ct);
        var linked = await db.MessageAttachments
            .Where(a => ids.Contains(a.Id) && a.WorkspaceId == ctx.WorkspaceId && a.UploaderAgentPk == ctx.AgentPk && a.MessageId == null)
            .ExecuteUpdateAsync(set => set.SetProperty(a => a.MessageId, messageId), ct);
        if (linked != ids.Count)
        {
            throw new ProblemException(StatusCodes.Status422UnprocessableEntity, AttachmentErrorCodes.AttachmentNotUsable,
                "An image is unknown, not yours, from another workspace, or already sent: upload it again.");
        }
    }

    /// <summary>PNG, JPEG, GIF or WebP by magic bytes; null for anything else.</summary>
    public static string? Sniff(ReadOnlySpan<byte> d)
    {
        if (d.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return "image/png";
        }

        if (d.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }))
        {
            return "image/jpeg";
        }

        if (d.StartsWith("GIF87a"u8) || d.StartsWith("GIF89a"u8))
        {
            return "image/gif";
        }

        return d.Length >= 12 && d.StartsWith("RIFF"u8) && d[8..12].SequenceEqual("WEBP"u8) ? "image/webp" : null;
    }

    private static string? CleanFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var bare = name.Replace('\\', '/');
        bare = bare[(bare.LastIndexOf('/') + 1)..];
        bare = new string(bare.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return bare.Length == 0 ? null : bare.Length <= Attachments.MaxFileNameLength ? bare : bare[..Attachments.MaxFileNameLength];
    }

    private static async Task<byte[]> ReadCappedAsync(Stream body, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > Attachments.MaxBytes)
            {
                throw TooLarge(buffer.Length + read);
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static ProblemException TooLarge(long size) =>
        new(StatusCodes.Status413PayloadTooLarge, AttachmentErrorCodes.AttachmentTooLarge,
            $"The image is over {Attachments.MaxBytes / (1024 * 1024)} MB ({size} bytes or more).");
}
