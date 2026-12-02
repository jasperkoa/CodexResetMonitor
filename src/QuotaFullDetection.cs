using System.Linq;

internal static class QuotaFullDetection
{
    public static bool ShouldSend(QuotaSample previous, QuotaSample current)
    {
        if (previous == null || current == null || previous.Error != null || current.Error != null ||
            string.IsNullOrEmpty(current.AccountKey) || current.AccountKey != previous.AccountKey ||
            string.IsNullOrEmpty(current.PlanType) || current.PlanType != previous.PlanType ||
            current.SampledAt <= previous.SampledAt || previous.Windows == null || current.Windows == null)
            return false;

        bool becameFull = false;
        foreach (var window in current.Windows.Where(window => window.LimitId == "codex"))
        {
            // A full short window can still be blocked by an exhausted weekly window, or vice versa.
            if (!(window.UsedPercent >= 0 && window.UsedPercent < 100))
                return false;

            if (window.UsedPercent == 0 && window.DurationMinutes > 0 &&
                previous.Windows.Any(old => old.LimitId == window.LimitId &&
                    old.IsSecondary == window.IsSecondary && old.DurationMinutes == window.DurationMinutes &&
                    old.UsedPercent > 0 && old.UsedPercent <= 100))
                becameFull = true;
        }
        return becameFull;
    }
}
