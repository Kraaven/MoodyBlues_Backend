using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MoodyBlues.Backend.Data;

namespace MoodyBlues.Backend.Sessions;

/// <summary>
/// The owner's notes on a session's timeline, <c>/api/sessions/{id}/notes</c>. Only the session's project owner may list, add, edit or
/// delete them (404 for anyone else, as for the session itself). Whether visitors of a share link see them is the session's
/// <c>ShareIncludeNotes</c> setting.
/// </summary>
public static class NoteEndpoints
{
    public const int MaxTextLength = 2000;

    /// <summary>The most notes one session may hold; keeps the share response and the timeline bounded.</summary>
    public const int MaxPerSession = 500;

    /// <summary>The latest moment a note may sit at (seconds); well beyond any session the limits allow.</summary>
    public const double MaxTimeSec = 7 * 24 * 3600;

    public static void Map(RouteGroupBuilder sessionGroup)
    {
        sessionGroup.MapGet("/notes", ListAsync);
        sessionGroup.MapPost("/notes", CreateAsync);
        sessionGroup.MapPut("/notes/{noteId:guid}", UpdateAsync);
        sessionGroup.MapDelete("/notes/{noteId:guid}", DeleteAsync);
    }

    public static async Task<IResult> ListAsync(string sessionId, ClaimsPrincipal principal, MoodyBluesDbContext db)
    {
        (IResult? error, Session? session) = await SessionEndpoints.CheckOwnershipAsync(sessionId, principal, db);
        if (error is not null)
        {
            return error;
        }

        List<Note> notes = await db.Notes.AsNoTracking()
            .Where(n => n.SessionId == session!.Id)
            .OrderBy(n => n.TimeSec).ThenBy(n => n.CreatedAtUtc)
            .ToListAsync();
        return Results.Ok(notes.Select(ToResponse).ToList());
    }

    public static async Task<IResult> CreateAsync(string sessionId, NoteRequest request, ClaimsPrincipal principal, MoodyBluesDbContext db)
    {
        (IResult? error, Session? session) = await SessionEndpoints.CheckOwnershipAsync(sessionId, principal, db);
        if (error is not null)
        {
            return error;
        }

        if (Validate(request) is { } invalid)
        {
            return Results.BadRequest(invalid);
        }

        if (await db.Notes.CountAsync(n => n.SessionId == session!.Id) >= MaxPerSession)
        {
            return Results.Conflict($"A session can hold at most {MaxPerSession} notes.");
        }

        DateTime now = DateTime.UtcNow;
        var note = new Note
        {
            Id = Guid.NewGuid(),
            SessionId = session!.Id,
            AuthorUserId = SessionEndpoints.UserIdOf(principal)!.Value,
            TimeSec = request.TimeSec,
            Text = request.Text!.Trim(),
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };
        db.Notes.Add(note);
        await db.SaveChangesAsync();
        return Results.Created($"/api/sessions/{session.Id}/notes/{note.Id}", ToResponse(note));
    }

    public static async Task<IResult> UpdateAsync(string sessionId, Guid noteId, NoteRequest request, ClaimsPrincipal principal, MoodyBluesDbContext db)
    {
        (IResult? error, Session? session) = await SessionEndpoints.CheckOwnershipAsync(sessionId, principal, db);
        if (error is not null)
        {
            return error;
        }

        Note? note = await db.Notes.FirstOrDefaultAsync(n => n.Id == noteId && n.SessionId == session!.Id);
        if (note is null)
        {
            return Results.NotFound();
        }

        if (Validate(request) is { } invalid)
        {
            return Results.BadRequest(invalid);
        }

        note.TimeSec = request.TimeSec;
        note.Text = request.Text!.Trim();
        note.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return Results.Ok(ToResponse(note));
    }

    public static async Task<IResult> DeleteAsync(string sessionId, Guid noteId, ClaimsPrincipal principal, MoodyBluesDbContext db)
    {
        (IResult? error, Session? session) = await SessionEndpoints.CheckOwnershipAsync(sessionId, principal, db);
        if (error is not null)
        {
            return error;
        }

        Note? note = await db.Notes.FirstOrDefaultAsync(n => n.Id == noteId && n.SessionId == session!.Id);
        if (note is null)
        {
            return Results.NotFound();
        }

        db.Notes.Remove(note);
        await db.SaveChangesAsync();
        return Results.NoContent();
    }

    private static string? Validate(NoteRequest request)
    {
        if (double.IsNaN(request.TimeSec) || double.IsInfinity(request.TimeSec) || request.TimeSec < 0 || request.TimeSec > MaxTimeSec)
        {
            return "timeSec must be a number of seconds from the start of the replay.";
        }

        string text = request.Text?.Trim() ?? string.Empty;
        return text.Length is 0 or > MaxTextLength ? $"A note of 1-{MaxTextLength} characters is required." : null;
    }

    internal static NoteResponse ToResponse(Note n) => new(n.Id, n.SessionId, n.TimeSec, n.Text, n.CreatedAtUtc, n.UpdatedAtUtc);
}
