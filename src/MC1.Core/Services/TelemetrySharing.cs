using MeshCore;

namespace MC1.Core.Services;

public enum TelemetryCategory { Battery, Location, Sensors }

/// <summary>Who may request a kind of telemetry from this radio.</summary>
public enum TelemetryAudience { Off = 0, Contacts = 1, Everyone = 2 }

/// <summary>The radio's sharing settings. Battery is the basis: without it, no telemetry is answered at all.</summary>
public sealed record TelemetryModes(TelemetryAudience Battery, TelemetryAudience Location, TelemetryAudience Sensors)
{
    public TelemetryAudience this[TelemetryCategory c] => c switch
    {
        TelemetryCategory.Battery => Battery,
        TelemetryCategory.Location => Location,
        _ => Sensors,
    };

    public TelemetryModes With(TelemetryCategory c, TelemetryAudience a) => c switch
    {
        TelemetryCategory.Battery => this with { Battery = a },
        TelemetryCategory.Location => this with { Location = a },
        _ => this with { Sensors = a },
    };

    public static TelemetryModes From(OtherParamsConfig c) => new(Audience(c.TelemetryModeBase), Audience(c.TelemetryModeLocation), Audience(c.TelemetryModeEnvironment));

    public static TelemetryModes From(SelfInfo s) => new(Audience(s.TelemetryModeBase), Audience(s.TelemetryModeLocation), Audience(s.TelemetryModeEnvironment));

    private static TelemetryAudience Audience(byte mode) => mode <= 2 ? (TelemetryAudience)mode : TelemetryAudience.Off;
}

public enum TelemetryAccess { Unavailable, Off, NotShared, Shared }

/// <summary>What one contact may request, from the radio's settings and the contact's own permissions.</summary>
public static class TelemetrySharing
{
    public static readonly IReadOnlyList<TelemetryCategory> Categories = [TelemetryCategory.Battery, TelemetryCategory.Location, TelemetryCategory.Sensors];

    public static ContactFlags Flag(TelemetryCategory c) => c switch
    {
        TelemetryCategory.Battery => ContactFlags.TelemetryBase,
        TelemetryCategory.Location => ContactFlags.TelemetryLocation,
        _ => ContactFlags.TelemetryEnvironment,
    };

    public static string Name(TelemetryCategory c) => c switch
    {
        TelemetryCategory.Battery => L.T("Battery"),
        TelemetryCategory.Location => L.T("Location"),
        _ => L.T("Sensors"),
    };

    public static (TelemetryAccess Access, IReadOnlyList<TelemetryCategory> Shared) Summarize(ContactFlags flags, TelemetryModes? modes)
    {
        if (modes is null) return (TelemetryAccess.Unavailable, []);
        if (modes.Battery == TelemetryAudience.Off) return (TelemetryAccess.Off, []);
        bool Shares(TelemetryCategory c) => modes[c] == TelemetryAudience.Everyone || (modes[c] == TelemetryAudience.Contacts && flags.HasFlag(Flag(c)));
        return Shares(TelemetryCategory.Battery) ? (TelemetryAccess.Shared, Categories.Where(Shares).ToList()) : (TelemetryAccess.NotShared, []);
    }

    /// <summary>The contact's permissions after changing one. Sharing anything needs battery sharing; stopping that stops all.</summary>
    public static ContactFlags Apply(ContactFlags flags, TelemetryCategory category, bool granted, TelemetryModes modes)
    {
        if (modes.Battery == TelemetryAudience.Contacts)
        {
            if (category == TelemetryCategory.Battery && !granted) return flags & ~ContactFlags.TelemetryAll;
            if (category != TelemetryCategory.Battery && granted) return flags | Flag(category) | ContactFlags.TelemetryBase;
        }
        return granted ? flags | Flag(category) : flags & ~Flag(category);
    }

    /// <summary>"Everyone: Battery · Contacts: Location, Sensors", for the settings page.</summary>
    public static string Describe(TelemetryModes? modes)
    {
        if (modes is null) return L.T("Unavailable");
        if (modes.Battery == TelemetryAudience.Off) return L.T("Off");
        // Contacts can't get more than battery sharing lets them ask for.
        var limited = modes.Battery == TelemetryAudience.Contacts;
        string Names(Func<TelemetryAudience, bool> which) => string.Join(", ", Categories.Where(c => which(modes[c])).Select(Name));
        var everyone = limited ? "" : Names(a => a == TelemetryAudience.Everyone);
        var contacts = limited ? Names(a => a != TelemetryAudience.Off) : Names(a => a == TelemetryAudience.Contacts);
        return string.Join(" · ", new[] { everyone.Length > 0 ? L.F("Everyone: {0}", everyone) : "", contacts.Length > 0 ? L.F("Contacts: {0}", contacts) : "" }.Where(s => s.Length > 0));
    }

    public static string DescribeContact(ContactFlags flags, TelemetryModes? modes) => Summarize(flags, modes) switch
    {
        (TelemetryAccess.Shared, var shared) => string.Join(", ", shared.Select(Name)),
        (TelemetryAccess.NotShared, _) => L.T("Not shared"),
        (TelemetryAccess.Off, _) => L.T("Off"),
        _ => L.T("Unavailable"),
    };

    /// <summary>What to explain under a contact's permissions.</summary>
    public static string Notes(ContactFlags flags, TelemetryModes? modes)
    {
        if (modes is null) return L.T("Connect this contact's radio to change telemetry sharing.");
        if (modes.Battery == TelemetryAudience.Off) return L.T("Telemetry sharing is turned off in Sharing permissions.");
        var notes = new List<string>();
        var others = new[] { TelemetryCategory.Location, TelemetryCategory.Sensors };
        if (modes.Battery == TelemetryAudience.Contacts)
        {
            if (!flags.HasFlag(ContactFlags.TelemetryBase))
            {
                var dependent = others.Where(c => modes[c] == TelemetryAudience.Contacts).Select(Name).ToList();
                notes.Add(dependent.Count == 0 ? L.T("Allow Battery to share telemetry with this contact.")
                    : L.F("Allow Battery to share telemetry with this contact. Allowing {0} also allows Battery.", string.Join(", ", dependent)));
            }
            else if (others.Where(c => modes[c] == TelemetryAudience.Everyone || (modes[c] == TelemetryAudience.Contacts && flags.HasFlag(Flag(c)))).Select(Name).ToList() is { Count: > 0 } stopped)
                notes.Add(L.F("Turning off Battery sharing also stops sharing {0} with this contact.", string.Join(", ", stopped)));
        }
        if (Categories.Any(c => modes[c] != TelemetryAudience.Contacts)) notes.Add(L.T("Change who can request each category in Sharing permissions."));
        return string.Join(" ", notes);
    }
}
