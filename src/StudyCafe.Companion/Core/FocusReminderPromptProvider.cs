namespace StudyCafe.Companion.Core;

public sealed record FocusReminderTrigger(int TotalActiveUnfocusedMinutes, int ReminderNumber);

public sealed record FocusReminderPrompt(
    string Title,
    string Message,
    string PrimaryButtonText,
    string PreCommitButtonText,
    int ActiveMinutes,
    int ReminderNumber);

/// <summary>
/// Generates varied, autonomy-supportive check-in prompts and live body-doubling cues
/// to prevent nudge blindness and psychological reactance.
/// </summary>
public static class FocusReminderPromptProvider
{
    public static FocusReminderPrompt Build(
        int activeMinutes,
        int reminderNumber,
        string phase,
        int participants,
        int preCommitMinutes)
    {
        int safeMinutes = Math.Max(1, activeMinutes);
        int safePreCommit = Math.Max(1, preCommitMinutes);
        string minuteLabel = safeMinutes == 1 ? "1m" : $"{safeMinutes}m";

        string primaryButton = phase is "signed_out" or "signing_in"
            ? "Sign in Now"
            : "Open Study Cafe";
        string preCommitButton = $"Open in {safePreCommit} min";

        bool hasLiveTablePeers = participants > 0 && phase is not ("left_table" or "signed_out" or "signing_in");
        int variant = Math.Max(0, reminderNumber - 1);

        if (hasLiveTablePeers && variant % 2 == 0)
        {
            string personWord = participants == 1 ? "person is" : "people are";
            string title = "Study Cafe • Your table is live";
            string message = variant == 0
                ? $"{participants} {personWord} at your table right now ({minuteLabel} off-timer). Hop back in?"
                : $"Your table is still active with {participants} {(participants == 1 ? "person" : "people")} ({minuteLabel} off-timer). Ready for a quick session?";
            return new FocusReminderPrompt(title, message, primaryButton, preCommitButton, safeMinutes, reminderNumber);
        }

        return (variant % 4) switch
        {
            0 => new FocusReminderPrompt(
                "Study Cafe • Quick check-in",
                $"You've been off-timer for {minuteLabel}. Is what you're doing intentional right now, or did you drift?",
                primaryButton,
                preCommitButton,
                safeMinutes,
                reminderNumber),
            1 => new FocusReminderPrompt(
                "Study Cafe • Ready to start?",
                $"Off-timer for {minuteLabel} — don't worry about finishing everything, just open up for 5 minutes.",
                primaryButton,
                preCommitButton,
                safeMinutes,
                reminderNumber),
            2 => new FocusReminderPrompt(
                "Study Cafe • Transition check-in",
                $"Still wrapping something up ({minuteLabel} off-timer), or ready to jump back into Study Cafe?",
                primaryButton,
                preCommitButton,
                safeMinutes,
                reminderNumber),
            _ => new FocusReminderPrompt(
                "Study Cafe • Gentle nudge",
                $"Off-timer for {minuteLabel}. Jump back in now, or let Study Cafe open automatically in {safePreCommit} min.",
                primaryButton,
                preCommitButton,
                safeMinutes,
                reminderNumber),
        };
    }
}
