using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MC1.Core.Models;
using MC1.Core.Services;
using MeshCore;

namespace MC1.Windows.ViewModels;

/// <summary>One kind of telemetry a contact may or may not request.</summary>
public sealed partial class TelemetryShareItem(ContactSharingViewModel owner, TelemetryCategory category) : ObservableObject
{
    private bool _setting;
    public TelemetryCategory Category { get; } = category;
    public string Name => TelemetrySharing.Name(Category);
    [ObservableProperty] private bool _isShared;
    [ObservableProperty] private bool _canChange;
    /// <summary>"Included", "Off" or "Requires Battery" when it isn't up to this switch.</summary>
    [ObservableProperty] private string _state = "";

    internal void Show(bool shared, bool canChange, string state)
    {
        _setting = true;
        (IsShared, CanChange, State) = (shared, canChange, state);
        _setting = false;
    }

    partial void OnIsSharedChanged(bool value)
    {
        if (!_setting) _ = owner.SetAsync(Category, value);
    }
}

/// <summary>What one contact may request from this radio; changes go to the radio at once.</summary>
public sealed partial class ContactSharingViewModel : ViewModelBase
{
    public ContactSharingViewModel(ContactRecord contact)
    {
        Contact = contact;
        Items = TelemetrySharing.Categories.Select(c => new TelemetryShareItem(this, c)).ToList();
        Refresh();
    }

    public ContactRecord Contact { get; private set; }
    public IReadOnlyList<TelemetryShareItem> Items { get; }
    public string Name => Contact.DisplayName;
    public string IconKey => Formatters.ContactIcon(Contact.ContactType);
    public string Color => Formatters.ContactColor(Contact.ContactType);
    public string? Emoji => Formatters.AvatarEmoji(Contact.DisplayName);
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _notes = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string? _error;

    /// <summary>The radio's settings; null while it isn't connected.</summary>
    internal static TelemetryModes? Modes => Core is { IsReady: true, SelfInfo: { } s } ? TelemetryModes.From(s) : null;

    public void Refresh()
    {
        Contact = Core.Db.GetContact(Contact.Id) ?? Contact;
        var (flags, modes) = (Contact.ContactFlags, Modes);
        Summary = TelemetrySharing.DescribeContact(flags, modes);
        Notes = TelemetrySharing.Notes(flags, modes);
        foreach (var i in Items)
        {
            var granted = flags.HasFlag(TelemetrySharing.Flag(i.Category));
            if (modes is null) i.Show(granted, false, "");
            else if (modes.Battery == TelemetryAudience.Off || modes[i.Category] == TelemetryAudience.Off) i.Show(false, false, L.T("Off"));
            else if (modes[i.Category] == TelemetryAudience.Contacts) i.Show(granted && (i.Category == TelemetryCategory.Battery || modes.Battery == TelemetryAudience.Everyone || flags.HasFlag(ContactFlags.TelemetryBase)), !Busy, "");
            else
            {
                // For everyone: it comes with the battery level, for those who get that.
                var asks = modes.Battery == TelemetryAudience.Everyone || flags.HasFlag(ContactFlags.TelemetryBase);
                i.Show(asks, false, asks ? L.T("Included") : L.T("Requires Battery"));
            }
        }
    }

    internal async Task SetAsync(TelemetryCategory category, bool share)
    {
        if (Modes is not { } modes || Busy) { Refresh(); return; }
        Busy = true;
        Error = null;
        try { await Core.Contacts.SetTelemetryPermissionsAsync(Contact, TelemetrySharing.Apply(Contact.ContactFlags, category, share, modes)); }
        catch (Exception ex) { Error = L.F("Telemetry permissions failed: {0}", ex.Message); }
        finally
        {
            Busy = false;
            Refresh();
        }
    }
}

/// <summary>"Sharing permissions": who may request battery, location and sensor readings, and which contacts.</summary>
public sealed partial class TelemetrySharingViewModel : ViewModelBase
{
    private List<ContactSharingViewModel> _all = [];
    private bool _loading;

    public TelemetrySharingViewModel()
    {
        Load();
        _all = Core.Contacts.GetAll().Where(c => c.ContactType == ContactType.Chat && !c.IsBlocked)
            .OrderBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase).Select(c => new ContactSharingViewModel(c)).ToList();
        ApplyFilter();
    }

    public IReadOnlyList<string> Audiences { get; } = [L.T("Off"), L.T("Contacts"), L.T("Everyone")];
    public ObservableCollection<ContactSharingViewModel> Contacts { get; } = [];
    [ObservableProperty] private int _battery;
    [ObservableProperty] private int _location;
    [ObservableProperty] private int _sensors;
    [ObservableProperty] private string _batteryNote = "";
    [ObservableProperty] private string _locationNote = "";
    [ObservableProperty] private string _sensorsNote = "";
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _canShareMore;
    [ObservableProperty] private bool _showContacts;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private bool _favoritesOnly;
    [ObservableProperty] private string? _emptyText;
    [ObservableProperty] private string? _error;

    partial void OnBatteryChanged(int value) => _ = SetAsync(TelemetryCategory.Battery, value);
    partial void OnLocationChanged(int value) => _ = SetAsync(TelemetryCategory.Location, value);
    partial void OnSensorsChanged(int value) => _ = SetAsync(TelemetryCategory.Sensors, value);
    partial void OnSearchChanged(string value) => ApplyFilter();
    partial void OnFavoritesOnlyChanged(bool value) => ApplyFilter();

    private void Load()
    {
        var modes = ContactSharingViewModel.Modes;
        IsConnected = modes is not null;
        modes ??= new(TelemetryAudience.Off, TelemetryAudience.Off, TelemetryAudience.Off);
        _loading = true;
        (Battery, Location, Sensors) = ((int)modes.Battery, (int)modes.Location, (int)modes.Sensors);
        _loading = false;
        CanShareMore = IsConnected && modes.Battery != TelemetryAudience.Off;
        ShowContacts = CanShareMore && TelemetrySharing.Categories.Any(c => modes[c] == TelemetryAudience.Contacts);
        var limited = modes.Battery == TelemetryAudience.Contacts;
        BatteryNote = !IsConnected ? L.T("Connect to your radio first.") : modes.Battery switch
        {
            TelemetryAudience.Off => L.T("No one can request your battery level or trace a path to you."),
            TelemetryAudience.Contacts => L.T("Only selected contacts can request your battery level or trace a path to you."),
            _ => L.T("Anyone can request your battery level or trace a path to you."),
        };
        LocationNote = !CanShareMore ? L.T("Allow Battery sharing to include location or sensor readings.") : modes.Location switch
        {
            TelemetryAudience.Off => L.T("The location in your adverts isn't affected."),
            TelemetryAudience.Contacts => limited ? L.T("Only contacts you allow below receive your location.") : L.T("Selected contacts receive your location. Everyone else can still request telemetry without it."),
            _ => limited ? L.T("Your location is included for every contact allowed to request telemetry.") : L.T("Anyone who requests telemetry also gets your location."),
        };
        SensorsNote = !CanShareMore ? "" : modes.Sensors switch
        {
            TelemetryAudience.Off => "",
            TelemetryAudience.Contacts => limited ? L.T("Only contacts you allow below receive temperature, humidity and other sensor readings.") : L.T("Selected contacts receive temperature, humidity and other sensor readings."),
            _ => limited ? L.T("Sensor readings are included for every contact allowed to request telemetry.") : L.T("Anyone who requests telemetry also gets sensor readings."),
        };
    }

    private async Task SetAsync(TelemetryCategory category, int value)
    {
        if (_loading || value is < 0 or > 2) return;
        var before = ContactSharingViewModel.Modes;
        if (before is null) { Load(); return; }
        Error = null;
        if (category == TelemetryCategory.Location && value == 2 && before.Location != TelemetryAudience.Everyone && !await AppHost.Dialogs.Confirm(L.T("Share location with everyone?"),
                before.Battery == TelemetryAudience.Contacts
                    ? L.T("Allowed contacts will receive your location now. If you later set Battery to Everyone, anyone on the mesh will receive it.")
                    : L.T("Anyone who requests telemetry will get your location."), L.T("Share location"))) { Load(); return; }
        try
        {
            await Core.Device.SetOtherParamsAsync(c =>
            {
                switch (category)
                {
                    case TelemetryCategory.Battery: c.TelemetryModeBase = (byte)value; break;
                    case TelemetryCategory.Location: c.TelemetryModeLocation = (byte)value; break;
                    default: c.TelemetryModeEnvironment = (byte)value; break;
                }
            });
        }
        catch (Exception ex) { Error = ex.Message; }
        Load();
        foreach (var c in _all) c.Refresh();
    }

    private void ApplyFilter()
    {
        var q = Search.Trim();
        Contacts.Clear();
        foreach (var c in _all.Where(c => (!FavoritesOnly || c.Contact.IsFavorite) && c.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase))) Contacts.Add(c);
        EmptyText = Contacts.Count > 0 ? null
            : _all.Count == 0 ? L.T("Add contacts to choose who can request telemetry.")
            : q.Length > 0 ? L.F("No contacts match “{0}”.", q)
            : L.T("Mark contacts as favorites to see them here.");
    }
}
