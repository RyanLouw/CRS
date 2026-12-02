using System.Data;
using System.Data.Common;
using CRS.Core.Models;
using CRS.Core.Models.DTO;
using CRS.Core.Models.ViewModels;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace CRS.Core.DataAccess;

public sealed class CallRatingDataAccess(CallRatingContext context, ADUsersContext users) : IRatingRepository
{
    public async Task<UserProfile?> GetUserAsync(Guid id, CancellationToken ct)
    {
        var user = await users.Users
            .AsNoTracking()
            .SingleOrDefaultAsync(user => user.Id == id, ct);

        if (user is null)
        {
            return null;
        }

        return new UserProfile(
            user.Id,
            user.Extension?.Trim() ?? string.Empty,
            user.DisplayName ?? string.Empty,
            user.Email);
    }
    public Task<IReadOnlyList<string>> GetReportedRecordingKeysAsync(Guid userId, DateOnly date, CancellationToken ct) => Run<IReadOnlyList<string>>(async () =>
    {
        var start = date.ToDateTime(TimeOnly.MinValue);
        var end = start.AddDays(1);
        return await context.CallRatings.AsNoTracking()
            .Where(r => r.UserID == userId && r.CallDateTime >= start && r.CallDateTime < end && r.call_id != null)
            .Select(r => r.call_id!).Distinct().ToArrayAsync(ct);
    });
    public async Task<Lookups> GetLookupsAsync(CancellationToken ct)
    {
        var problems = await context.Problems
            .AsNoTracking()
            .Where(problem => problem.Active == true)
            .OrderBy(problem => problem.Id)
            .Select(problem => new Lookup(
                problem.Id,
                problem.Name ?? string.Empty))
            .ToListAsync(ct);

        var pharmacies = await context.Pharmacies
            .AsNoTracking()
            .Where(pharmacy => pharmacy.Active == true)
            .OrderBy(pharmacy => pharmacy.Id)
            .Select(pharmacy => new Lookup(
                pharmacy.Id,
                pharmacy.Name ?? string.Empty))
            .ToListAsync(ct);

        var statuses = await context.Statuses
            .AsNoTracking()
            .Where(status => status.Active == true)
            .OrderBy(status => status.Id)
            .Select(status => new Lookup(
                status.Id,
                status.Name ?? string.Empty))
            .ToListAsync(ct);

        var reasons = await context.Reasons
            .AsNoTracking()
            .Where(reason => reason.Active == true)
            .OrderBy(reason => reason.Id)
            .Select(reason => new Lookup(
                reason.Id,
                reason.Name ?? string.Empty))
            .ToListAsync(ct);

        return new Lookups(
            problems,
            pharmacies,
            statuses,
            reasons);
    }
    public Task<IReadOnlyList<CallRating>> GetRatingsAsync(long? status, CancellationToken ct) => Run<IReadOnlyList<CallRating>>(async () =>
    {
        var rows = await context.CallRatings.AsNoTracking().Where(r => !status.HasValue || r.HelpDeskStatusID == status)
            .OrderByDescending(r => r.CaptureDate).ThenByDescending(r => r.CallRatingID).ToListAsync(ct);
        return await Describe(rows.Select(Map).ToArray(), ct);
    });
    public Task<CallRating?> FindAsync(long id, CancellationToken ct) => Run(async () =>
    {
        var rating = await context.CallRatings.AsNoTracking().SingleOrDefaultAsync(r => r.CallRatingID == id, ct);
        return rating is null ? null : (await Describe([Map(rating)], ct)).Single();
    });
    private async Task<IReadOnlyList<CallRating>> Describe( IReadOnlyList<CallRating> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return rows;
        }

        var userIds = rows
            .Select(rating => rating.UserId)
            .Distinct()
            .ToArray();

        var reportingUsers = await users.Users
            .AsNoTracking()
            .Where(user => userIds.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, ct);

        var extensions = rows
            .Select(rating => rating.Extension.Trim())
            .Where(extension => extension.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var extensionUsers = await users.Users
            .AsNoTracking()
            .Where(user =>
                user.Extension != null &&
                extensions.Contains(user.Extension.Trim()))
            .ToListAsync(ct);

        var usersByExtension = extensionUsers.ToLookup(
            user => user.Extension!.Trim(),
            StringComparer.OrdinalIgnoreCase);

        var pharmacies = await context.Pharmacies
            .AsNoTracking()
            .ToDictionaryAsync(pharmacy => pharmacy.Id, ct);

        var statuses = await context.Statuses
            .AsNoTracking()
            .ToDictionaryAsync(status => status.Id, ct);

        var reasons = await context.Reasons
            .AsNoTracking()
            .ToDictionaryAsync(reason => reason.Id, ct);

        var results = new List<CallRating>(rows.Count);

        foreach (var rating in rows)
        {
            var extension = rating.Extension.Trim();
            var reportingUser =
                reportingUsers.GetValueOrDefault(rating.UserId);

            var matchingUsers = usersByExtension[extension].ToArray();

            var emails = matchingUsers
                .Select(user => user.Email?.Trim())
                .Where(email => !string.IsNullOrWhiteSpace(email))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            string? feedbackEmail = null;

            if (emails.Length == 1)
            {
                feedbackEmail = emails[0];
            }
            else if (emails.Length > 1)
            {
                var matchingReporter = matchingUsers
                    .FirstOrDefault(user => user.Id == rating.UserId);

                feedbackEmail = matchingReporter?.Email?.Trim();

                if (string.IsNullOrWhiteSpace(feedbackEmail))
                {
                    Log.Warning(
                        "Feedback recipient unresolved for rating {RatingId}; " +
                        "the extension has multiple email addresses",
                        rating.Id);
                }
            }

            results.Add(rating with
            {
                DisplayName =
                    reportingUser?.DisplayName ?? string.Empty,

                Email = feedbackEmail,

                Pharmacy =
                    pharmacies.GetValueOrDefault(
                        rating.PharmacyId ?? 0)?.Name ?? string.Empty,

                Status =
                    statuses.GetValueOrDefault(
                        rating.StatusId)?.Name ?? string.Empty,

                Reason =
                    reasons.GetValueOrDefault(
                        rating.ReasonId ?? 0)?.Name ?? string.Empty
            });
        }

        return results;
    }
    public Task<bool> AddAsync(CallRating rating, CancellationToken ct) => Run(async () =>
    {
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (await context.CallRatings.AnyAsync(r => r.UserID == rating.UserId && r.call_id == rating.RecordingKey && r.CallDateTime == rating.CallDateTime, ct))
        {
            await transaction.CommitAsync(ct);
            return false;
        }
        var entity = new CallRatingEntity
        {
            UserID = rating.UserId,
            CaptureDate = rating.CaptureDate,
            Ext = rating.Extension,
            CallDate = rating.CallDateTime?.ToString("yyyy-MM-dd"),
            CallTime = rating.CallDateTime?.ToString("HH:mm:ss"),
            NumberPhoned = rating.NumberPhoned,
            Problems = rating.Problems,
            OtherProblem = rating.OtherProblem,
            CallDateTime = rating.CallDateTime,
            WiFi = rating.WiFi,
            LAN = rating.LAN,
            ClientIP = rating.ClientIP,
            HostIP = rating.HostIP,
            call_id = rating.RecordingKey,
            HelpDeskStatusID = 1,
            PharmacyID = rating.PharmacyId
        };
        context.CallRatings.Add(entity);
        await context.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        context.Entry(entity).State = EntityState.Detached;
        Log.Information("Call rating written through EF Core");
        return true;
    });
    public Task<bool> UpdateAsync(long id, Guid userId, DateTime at, UpdateInput input, CancellationToken ct) => Run(async () =>
    {
        var rating = await context.CallRatings.SingleOrDefaultAsync(r => r.CallRatingID == id, ct);
        if (rating is null)
        {
            return false;
        }

        rating.HelpDeskStatusID = input.StatusId;
        rating.HelpDeskReasonID = input.ReasonId;
        rating.ITNote = input.Note?.Trim();
        rating.ITUpdateByUserID = userId;
        rating.ITUpdateDate = at;
        try { await context.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { context.Entry(rating).State = EntityState.Detached; return false; }
        context.Entry(rating).State = EntityState.Detached;
        Log.Information("Help-desk update written through EF Core");
        return true;
    });
    private static CallRating Map(CallRatingEntity r) => new()
    {
        Id = r.CallRatingID,
        UserId = r.UserID ?? Guid.Empty,
        CaptureDate = r.CaptureDate ?? DateTime.MinValue,
        Extension = r.Ext ?? "",
        CallDateTime = r.CallDateTime,
        CallDate = r.CallDate,
        CallTime = r.CallTime,
        NumberPhoned = r.NumberPhoned ?? "",
        Problems = r.Problems ?? "",
        OtherProblem = r.OtherProblem,
        RecordingKey = r.call_id ?? "",
        ClientIP = r.ClientIP,
        HostIP = r.HostIP,
        WiFi = r.WiFi,
        LAN = r.LAN,
        PharmacyId = r.PharmacyID,
        StatusId = r.HelpDeskStatusID ?? 0,
        ReasonId = r.HelpDeskReasonID,
        ITNote = r.ITNote,
        UpdatedBy = r.ITUpdateByUserID,
        UpdatedAt = r.ITUpdateDate
    };
    private static async Task<T> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            Log.Error(ex,
                "EF Core database operation failed with {ErrorType}",
                ex.GetType().Name);

            throw new DependencyException(
                "The database operation failed. Please try again or contact IT.",
                ex);
        }
    }

   



}




