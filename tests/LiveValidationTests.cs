using Jellyfin.Plugin.RemoteAdminDesk.MediaManagement;

internal static class LiveValidationTests
{
    internal static async Task Run()
    {
        static IntegrationObservation Observe(AccessStatus access, params CapabilityStatus[] statuses) =>
            new(IntegrationId.Sonarr, DateTimeOffset.UtcNow, Connectivity.Reachable, access, Compatibility.Unknown,
                ServiceHealth.Unknown, null, null, statuses.Select((status, index) => new CapabilityObservation($"c{index}", status, [])).ToArray());
        Check(LiveValidation.Classify(Observe(AccessStatus.Authenticated, CapabilityStatus.Available, CapabilityStatus.Available)) == "passed"
            && LiveValidation.Classify(Observe(AccessStatus.Authenticated, CapabilityStatus.Available, CapabilityStatus.Degraded)) == "partial"
            && LiveValidation.Classify(Observe(AccessStatus.AuthenticationFailed)) == "failed"
            && LiveValidation.Classify(Observe(AccessStatus.Unknown, CapabilityStatus.Unavailable)) == "failed",
            "Live validation outcome classification is wrong.");

        // With no RAD_LIVE_* variables every service is skipped, nothing is contacted, and the run succeeds.
        var saved = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(key => key.StartsWith("RAD_LIVE_", StringComparison.Ordinal))
            .ToDictionary(key => key, key => Environment.GetEnvironmentVariable(key));
        foreach (var key in saved.Keys) Environment.SetEnvironmentVariable(key, null);
        try
        {
            using var output = new StringWriter();
            Check(await LiveValidation.Run(output) == 0 && output.ToString().Split("\"skipped\"").Length - 1 == 7,
                "An unconfigured live run must skip all seven services.");
        }
        finally
        {
            foreach (var (key, value) in saved) Environment.SetEnvironmentVariable(key, value);
        }
        Console.WriteLine("Live validation classification and unconfigured skip passed.");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
