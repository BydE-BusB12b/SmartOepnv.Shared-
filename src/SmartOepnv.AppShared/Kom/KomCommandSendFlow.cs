using System.Windows;
using System.Windows.Controls;
using SmartOepnv.Core;
using SmartOepnv.Core.Dropbox;

namespace SmartOepnv.AppShared.Kom;

public enum KomCommandSendOutcome
{
    Success,
    UploadFailed,
    AckError,
    Timeout,
    ProgressOnly
}

/// <summary>Senden + „Gesendet“-Hinweis + Warten auf Fahrzeug-Ack (wie Haupthandy).</summary>
public static class KomCommandSendFlow
{
    private static void SetStatus(TextBlock? statusLine, string text)
    {
        if (statusLine is null)
        {
            return;
        }

        if (statusLine.CheckAccess())
        {
            statusLine.Text = text;
            return;
        }

        statusLine.Dispatcher.Invoke(() => statusLine.Text = text);
    }

    public static async Task<KomCommandSendOutcome> ExecuteAsync(
        Window owner,
        TextBlock? statusLine,
        string vehicleDisplayName,
        string vehiclePhone,
        string commandType,
        Func<CancellationToken, Task<long>> uploadAsync,
        CancellationToken ct = default,
        Action? onProgressAck = null)
    {
        SetStatus(statusLine, "Wird gesendet.");
        long commandId;
        try
        {
            commandId = await uploadAsync(ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetStatus(statusLine, $"Fehler: {ex.Message}");
            return KomCommandSendOutcome.UploadFailed;
        }

        ct.ThrowIfCancellationRequested();
        if (commandId <= 0)
        {
            SetStatus(statusLine, "Senden fehlgeschlagen.");
            return KomCommandSendOutcome.UploadFailed;
        }

        var pa = commandType == KomLeitstelleDurchsageService.CommandType;
        SetStatus(statusLine, "Senden erfolgreich.");
        if (!pa) KomCommandAckFeedback.ShowSent(
            owner,
            vehicleDisplayName,
            KomCommandAckService.SentHintFor(commandType, vehicleDisplayName));

        SetStatus(statusLine, pa ? "🔵 Durchsage übertragen. Warte auf Fahrzeug …" : "Senden erfolgreich. Warte auf Fahrzeug …");
        ct.ThrowIfCancellationRequested();
        var progressShown = false;
        var ack = await KomCommandAckService.WaitForAckAsync(
            AppServices.Dropbox,
            vehiclePhone,
            commandId,
            ct,
            onProgress: progress =>
            {
                owner.Dispatcher.Invoke(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    if (pa) { progressShown=true; SetStatus(statusLine,progress.Message); return; }
                    if (progressShown)
                    {
                        return;
                    }

                    progressShown = true;
                    KomCommandAckFeedback.ShowAckResult(
                        owner,
                        vehicleDisplayName,
                        progress.Message,
                        progress.IsSuccess,
                        commandType);
                    SetStatus(statusLine, progress.Message);
                    onProgressAck?.Invoke();
                });
            },
            commandType: commandType).ConfigureAwait(true);

        ct.ThrowIfCancellationRequested();
        if (ack is not null)
        {
            KomCommandAckFeedback.ShowAckResult(
                owner,
                vehicleDisplayName,
                ack.Message,
                ack.IsSuccess,
                commandType);
            SetStatus(statusLine, FormatFinalStatus(commandType, ack));
            return ack.IsSuccess ? KomCommandSendOutcome.Success : KomCommandSendOutcome.AckError;
        }

        if (progressShown)
        {
            var partialMessage = string.Equals(
                commandType,
                RemoteManualUpdateService.CommandType,
                StringComparison.Ordinal)
                ? "Update läuft auf dem Fahrzeug – keine Abschlussmeldung (Zeitüberschreitung)."
                : string.Equals(commandType, KomLeitstelleDurchsageService.CommandType, StringComparison.Ordinal)
                    ? "Durchsage läuft – keine Abschlussmeldung (Zeitüberschreitung)."
                    : "Befehl läuft – keine Abschlussmeldung (Zeitüberschreitung).";
            KomCommandAckFeedback.ShowAckResult(
                owner,
                vehicleDisplayName,
                partialMessage,
                success: false,
                commandType);
            SetStatus(statusLine, partialMessage);
            return KomCommandSendOutcome.ProgressOnly;
        }

        const string timeoutMessage = "Keine Rückmeldung vom Fahrzeug (Zeitüberschreitung).";
        KomCommandAckFeedback.ShowAckResult(
            owner,
            vehicleDisplayName,
            timeoutMessage,
            success: false,
            commandType);
        SetStatus(statusLine, timeoutMessage);
        return KomCommandSendOutcome.Timeout;
    }

    private static string FormatFinalStatus(string commandType, KomCommandAckService.AckResult ack)
    {
        if (ack.IsSuccess)
        {
            return string.IsNullOrWhiteSpace(ack.Message)
                ? KomCommandAckService.DefaultSuccessMessage(commandType)
                : ack.Message;
        }

        if (string.Equals(commandType, KomRemoteRouteService.CommandType, StringComparison.Ordinal) &&
            string.IsNullOrWhiteSpace(ack.Message))
        {
            return "Route nicht verfügbar.";
        }

        return string.IsNullOrWhiteSpace(ack.Message)
            ? "Fehler vom Fahrzeug."
            : ack.Message;
    }

    /// <summary>
    /// Sendet Befehl, schließt den Dialog sofort danach.
    /// Rückmeldung vom Fahrzeug erscheint später als separates Statusfenster (blockiert die Leitstelle nicht).
    /// </summary>
    /// <param name="releaseCloseGuard">
    /// Muss den Close-Guard freigeben (<see cref="KomSendDialogGuard.EndSend"/>), bevor der Dialog geschlossen wird.
    /// </param>
    public static async Task<bool> SendAndReleaseDialogAsync(
        Window dialog,
        TextBlock? statusLine,
        string vehicleDisplayName,
        string vehiclePhone,
        string commandType,
        Func<CancellationToken, Task<long>> uploadAsync,
        Action? releaseCloseGuard = null,
        CancellationToken ct = default)
    {
        SetStatus(statusLine, "Wird gesendet.");
        long commandId;
        try
        {
            commandId = await uploadAsync(ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetStatus(statusLine, $"Fehler: {ex.Message}");
            return false;
        }

        if (commandId <= 0)
        {
            SetStatus(statusLine, "Senden fehlgeschlagen.");
            return false;
        }

        SetStatus(statusLine, "Senden erfolgreich.");
        var feedbackOwner = KomFeedbackOwner.Resolve(dialog);
        KomCommandAckFeedback.ShowSent(
            feedbackOwner,
            vehicleDisplayName,
            commandType==ZblMessageService.CommandType && AppServices.Dropbox.Settings.UseServer
                ? "Vom Server angenommen. Empfang und Fahrerbestätigung unter Zustellstatus."
                : KomCommandAckService.SentHintFor(commandType, vehicleDisplayName));

        // Guard zuerst freigeben – sonst verhindert Closing-Cancel das Schließen
        // und die Statuszeile bleibt dauerhaft auf „Wird gesendet.“ stehen.
        releaseCloseGuard?.Invoke();
        dialog.DialogResult = true;
        dialog.Close();

        _ = WaitForAckAndNotifyAsync(
            feedbackOwner,
            vehicleDisplayName,
            vehiclePhone,
            commandType,
            commandId);

        return true;
    }

    private static async Task WaitForAckAndNotifyAsync(
        Window feedbackOwner,
        string vehicleDisplayName,
        string vehiclePhone,
        string commandType,
        long commandId)
    {
        try
        {
            var progressShown = false;
            var ack = await KomCommandAckService.WaitForAckAsync(
                AppServices.Dropbox,
                vehiclePhone,
                commandId,
                CancellationToken.None,
                onProgress: progress =>
                {
                    Application.Current?.Dispatcher.Invoke(() =>
                    {
                        if (progressShown)
                        {
                            return;
                        }

                        progressShown = true;
                        KomCommandAckFeedback.ShowAckResult(
                            feedbackOwner,
                            vehicleDisplayName,
                            progress.Message,
                            progress.IsSuccess,
                            commandType);
                    });
                },
                commandType: commandType).ConfigureAwait(false);

            Application.Current?.Dispatcher.Invoke(() =>
                NotifyFinalAck(feedbackOwner, vehicleDisplayName, commandType, ack, progressShown));
        }
        catch (Exception ex)
        {
            Application.Current?.Dispatcher.Invoke(() =>
                KomCommandAckFeedback.ShowAckResult(
                    feedbackOwner,
                    vehicleDisplayName,
                    $"Rückmeldung fehlgeschlagen: {ex.Message}",
                    success: false,
                    commandType));
        }
    }

    private static void NotifyFinalAck(
        Window feedbackOwner,
        string vehicleDisplayName,
        string commandType,
        KomCommandAckService.AckResult? ack,
        bool progressShown)
    {
        if (ack is not null)
        {
            KomCommandAckFeedback.ShowAckResult(
                feedbackOwner,
                vehicleDisplayName,
                ack.Message,
                ack.IsSuccess,
                commandType);
            return;
        }

        if (progressShown)
        {
            var partialMessage = string.Equals(
                commandType,
                RemoteManualUpdateService.CommandType,
                StringComparison.Ordinal)
                ? "Update läuft auf dem Fahrzeug – keine Abschlussmeldung (Zeitüberschreitung)."
                : string.Equals(commandType, KomLeitstelleDurchsageService.CommandType, StringComparison.Ordinal)
                    ? "Durchsage läuft – keine Abschlussmeldung (Zeitüberschreitung)."
                    : "Befehl läuft – keine Abschlussmeldung (Zeitüberschreitung).";
            KomCommandAckFeedback.ShowAckResult(
                feedbackOwner,
                vehicleDisplayName,
                partialMessage,
                success: false,
                commandType);
            return;
        }

        KomCommandAckFeedback.ShowAckResult(
            feedbackOwner,
            vehicleDisplayName,
            commandType==ZblMessageService.CommandType && AppServices.Dropbox.Settings.UseServer
                ? "Noch keine direkte Fahrzeugrückmeldung. Bitte den Zustellstatus prüfen."
                : "Keine Rückmeldung vom Fahrzeug (Zeitüberschreitung).",
            success: false,
            commandType);
    }
}
