using System.Net.Mail;
using CRS.Core.Models;
using CRS.Core.Models.DTO;
using Serilog;
using Microsoft.Extensions.Options;

namespace CRS.Core.Notifications;

public sealed class SmtpRatingNotifier(IEmailSender sender, IOptions<SmtpOptions> options) : IRatingNotifier
{
    public async Task NotifyAsync(CallRating rating, bool updated, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SmtpOptions settings;
        try
        {
            settings = options.Value;
        }
        catch (InvalidOperationException)
        {
            Log.Warning("SMTP settings could not be bound. Check Smtp:Port, Smtp:EnableSsl, and Smtp:TimeoutSeconds for unresolved deployment tokens or invalid values.");
            throw;
        }
        var helpDesk = settings.HelpDesk;
        if (string.IsNullOrWhiteSpace(helpDesk) ||
            (helpDesk.StartsWith("#{", StringComparison.Ordinal) && helpDesk.EndsWith("}#", StringComparison.Ordinal)))
        {
            Log.Warning("Smtp:HelpDesk is missing or still contains a deployment token");
            throw new DependencyException("The help-desk email recipient is not configured.");
        }

        var subject = updated ? "Status Of Call Rating For Ext: " + rating.Extension.Trim()
            : "Call Rating For Ext: " + rating.Extension.Trim();
        Exception? failure = null;
        try { await sender.SendAsync(new(helpDesk, subject, RatingEmailTemplates.Render(rating, updated)), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            failure = ex;
            LogDeliveryFailure("Help-desk", ex);
        }
        // The legacy workflow attempts user feedback independently of help-desk delivery.
        if (updated && rating.StatusId == 2 && !string.IsNullOrWhiteSpace(rating.Email))
        {
            var recipient = rating.Email;
            var date = rating.CallDate ?? rating.CallDateTime?.ToString("yyyy-MM-dd");
            var time = rating.CallTime ?? rating.CallDateTime?.ToString("HH:mm:ss");
            try
            {
                await sender.SendAsync(new(recipient, $"Call Feedback : {rating.NumberPhoned.Trim()} at {time} {date}",
                    RatingEmailTemplates.Render(rating, updated, userFeedback: true)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure = ex;
                LogDeliveryFailure("User feedback", ex);
            }
        }
        if (failure is not null)
        {
            throw new DependencyException("One or more email notifications could not be delivered.");
        }

        Log.Information("Rating notification delivery completed; update {IsUpdate}", updated);
    }
    private static void LogDeliveryFailure(string notification, Exception error)
    {
        Log.Warning("{Notification} email failed. Error type {ErrorType}, SMTP status {SmtpStatus}, inner error type {InnerErrorType}, configuration issue {ConfigurationIssue}",
            notification, error.GetType().Name, (error as SmtpException)?.StatusCode,
            error.InnerException?.GetType().Name, (error as DependencyException)?.Message);
    }
}
