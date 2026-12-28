using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SmartOepnv.AppShared.Helpers;
using SmartOepnv.AppShared.RoutePath;
using SmartOepnv.AppShared.Sev;
using SmartOepnv.AppShared.Views;
using SmartOepnv.Core;
using SmartOepnv.Core.Dienstvorlagen;
using SmartOepnv.Core.RoutePackage;
using SmartOepnv.Core.RoutePath;

namespace SmartOepnv.AppShared.ViewModels;

public partial class RoutesViewModel : ObservableObject, IEditorAreaViewModel
{
    private const int SaveSuccessFeedbackMs = 5000;

    private readonly EditorAreaSyncState _sync = new();
    private CancellationTokenSource? _saveButtonFeedbackCts;
    private readonly SearchQueryDebouncer _searchDebouncer;
    /// <summary>Verschieben/Löschen: UI sofort, Package-Save gebündelt (sonst Full-Sync pro Klick).</summary>
    private readonly SearchQueryDebouncer _persistDebouncer;

    [ObservableProperty] private string? selectedRoute;
    [ObservableProperty] private bool listByRouteChain;
    [ObservableProperty] private bool showCalendar;
    private DateOnly _calendarMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    public ObservableCollection<RouteChainCalendarDay> CalendarDays { get; } = [];
    public ObservableCollection<RouteChainCalendarWeek> CalendarWeeks { get; } = [];
    private IReadOnlyList<string> _openedChainRoutes = [];
    private readonly Dictionary<string, string> _chainLabels = new(StringComparer.Ordinal);
    private string? _selectedChainHead;
    private IReadOnlyList<string> _sequenceGroupTrips = [];
    [ObservableProperty] private RouteStopItem? selectedStop;
    [ObservableProperty] private string statusMessage = "Bitte zuerst ein Route-Paket importieren.";
    [ObservableProperty] private string searchQuery = string.Empty;
    [ObservableProperty] private string routeOperatingDaysDisplay = string.Empty;
    [ObservableProperty] private bool routeOnlySchoolHolidays;
    [ObservableProperty] private bool routeOnlyOutsideSchoolHolidays;
    [ObservableProperty] private string routeDateFrom = string.Empty;
    [ObservableProperty] private string routeDateTo = string.Empty;
    [ObservableProperty] private string routeDateRangeDisplay = string.Empty;
    [ObservableProperty] private string routeOperatingDatesText = string.Empty;
    [ObservableProperty] private string routeOperatingDatesDisplay = string.Empty;
    [ObservableProperty] private string routeInteriorDisplayDestination = string.Empty;

    [ObservableProperty] private string routeInteriorHint = string.Empty;
    [ObservableProperty] private string routeAnnouncementVoice = AnnouncementVoiceFiles.PetraLabel;
    [ObservableProperty] private int ds009TextMaxLength = PlanerDs009TextLength.Length20;
    [ObservableProperty] private bool routeItcsRouteListEnabled = true;
    [ObservableProperty] private bool routeMainDeviceOnly;
    [ObservableProperty] private bool saveButtonIsSuccess;
    [ObservableProperty] private bool isRouteSettingsExpanded;
    /// <summary>Erhöhen, damit die Zeit-Warnungsfarbe in der Haltestellenliste neu gebunden wird.</summary>
    [ObservableProperty] private int stopTimeOrderWarningTick;
    /// <summary>Erhöhen, damit Routenwechsel-Zeile unter Endhaltestelle live aktualisiert wird.</summary>
    [ObservableProperty] private int routeChangeDisplayTick;
    [ObservableProperty] private bool hasAnyStopTimeOrderWarning;
    [ObservableProperty] private string stopTimeOrderWarningText = string.Empty;

    public IReadOnlyList<string> AnnouncementVoiceChoices { get; } =
        [AnnouncementVoiceFiles.PetraLabel, AnnouncementVoiceFiles.Voice2Label];

    public string RouteSettingsButtonLabel =>
        IsRouteSettingsExpanded ? "Verkehrstage & Gültigkeit ausblenden" : "Verkehrstage & Gültigkeit";

    private readonly HashSet<int> _stopTimeOrderWarningIndices = [];
    private bool _suppressOperatingDaySync;
    private bool _suppressSchoolHolidaySync;
    private bool _suppressDateRangeSync;
    private bool _suppressOperatingDatesSync;
    private bool _suppressInteriorDestinationSync;
    private bool _suppressInteriorHintSync;
    private bool _suppressAnnouncementVoiceSync;
    private bool _suppressItcsRouteListSync;
    private bool _suppressMainDeviceOnlySync;
    /// <summary>
    /// True während Verkehrstage den Routenschlüssel umbenennen – Bereich „Verkehrstage &amp; Gültigkeit“ offen lassen.
    /// </summary>
    private bool _keepRouteSettingsExpandedOnRouteChange;

    private bool _needsStopTemplateEnrich;

    private readonly List<string> _allRoutes = [];
    /// <summary>Vorsortierte Gesamtliste – Filter behält die Reihenfolge ohne erneutes Parse/Sort.</summary>
    private List<string> _sortedAllRoutes = [];
    /// <summary>Suchtext pro Routenschlüssel (einmal geparst beim Laden).</summary>
    private readonly Dictionary<string, string> _routeSearchHaystack = new(StringComparer.Ordinal);
    private readonly BulkObservableCollection<string> _filteredRoutes = new();

    public ObservableCollection<string> FilteredRoutes => _filteredRoutes;
    public ObservableCollection<RouteStopItem> Stops { get; } = new();
    public ObservableCollection<OperatingDayOptionItem> RouteOperatingDaySelections { get; } = [];

    public bool HasRouteOperatingDaysDisplay => !string.IsNullOrWhiteSpace(RouteOperatingDaysDisplay);
    public bool HasRouteDateRangeDisplay => !string.IsNullOrWhiteSpace(RouteDateRangeDisplay);
    public bool HasRouteOperatingDatesDisplay => !string.IsNullOrWhiteSpace(RouteOperatingDatesDisplay);

    public RoutesViewModel()
    {
        // 200 ms: Tippen (z. B. RE13) darf nicht nach jedem Zeichen die Liste + ggf. Halte neu laden.
        _searchDebouncer = new SearchQueryDebouncer(ApplyRouteFilter, delayMilliseconds: 40);
        _persistDebouncer = new SearchQueryDebouncer(CommitChangesIfDirty, delayMilliseconds: 450);
        Ds009TextMaxLength = PlanerDs009TextLength.Read();
        PlanerDs009TextLength.Changed += OnPlanerDs009TextLengthChanged;

        foreach (var (day, name) in DutyOperatingDayHelper.AllDays)
        {
            var item = new OperatingDayOptionItem(day, name);
            AttachRouteOperatingDayHandler(item);
            RouteOperatingDaySelections.Add(item);
        }

        if (AppServices.IsInitialized)
        {
            // Pending Move/Delete vor Export/Dropbox flushen
            AppServices.RegisterFlushBeforeExport(FlushPendingPersist);
        }

        SevTftCoordinator.StatusChanged += OnSevTftStatus;
    }

    private void OnSevTftStatus(string message)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            StatusMessage = message;
            return;
        }

        dispatcher.BeginInvoke(() => StatusMessage = message);
    }

    private void SchedulePersist() => _persistDebouncer.Schedule();

    private void FlushPendingPersist() => _persistDebouncer.ApplyNow();

    /// <summary>
    /// Nach Haltestellen-Dialog: Paket verzögert speichern, UI sofort freigeben.
    /// </summary>
    public void SchedulePersistAfterStopEdit()
    {
        CancelSaveButtonSuccessFeedback();
        if (!_sync.HasPendingChanges)
        {
            _sync.MarkDirty();
        }

        StatusMessage = "Haltestellen-Änderungen – speichern…";
        SchedulePersist();
    }

    public bool IsDs009Length16 => Ds009TextMaxLength == PlanerDs009TextLength.Length16;
    public bool IsDs009Length20 => Ds009TextMaxLength == PlanerDs009TextLength.Length20;

    partial void OnDs009TextMaxLengthChanged(int value)
    {
        OnPropertyChanged(nameof(IsDs009Length16));
        OnPropertyChanged(nameof(IsDs009Length20));
        if (!string.IsNullOrEmpty(RouteInteriorDisplayDestination) &&
            RouteInteriorDisplayDestination.Length > value)
        {
            RouteInteriorDisplayDestination = RouteInteriorDisplayDestination[..value];
        }
    }

    private void OnPlanerDs009TextLengthChanged() =>
        Ds009TextMaxLength = PlanerDs009TextLength.Read();

    [RelayCommand]
    private void SetDs009TextLength(string? lengthText)
    {
        if (!int.TryParse(lengthText, out var length))
        {
            return;
        }

        PlanerDs009TextLength.Save(length);
        Ds009TextMaxLength = PlanerDs009TextLength.Read();
    }

    public bool HasPendingChanges => _sync.HasPendingChanges;

    public void RefreshFromEditorIfNeeded()
    {
        if (!_sync.ShouldRefresh(_allRoutes.Count > 0))
        {
            return;
        }

        RefreshFromEditorCore();
    }

    public void RefreshFromEditor() => RefreshFromEditorCore();

    /// <summary>Wählt eine Fahrt in der Routenliste (z. B. aus dem Bildfahrplan).</summary>
    public bool TrySelectRoute(string? routeKey)
    {
        if (string.IsNullOrWhiteSpace(routeKey))
        {
            return false;
        }

        RefreshFromEditorIfNeeded();
        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return false;
        }

        if (_allRoutes.Count == 0)
        {
            RefreshFromEditorCore();
        }

        var match = _allRoutes.FirstOrDefault(r => RouteDisplayHelper.RouteKeysMatch(r, routeKey));
        if (match is null)
        {
            // Alias / kanonischer Key
            match = editor.RouteNames.FirstOrDefault(r => RouteDisplayHelper.RouteKeysMatch(r, routeKey));
            if (match is null)
            {
                return false;
            }

            if (!_allRoutes.Contains(match))
            {
                _allRoutes.Add(match);
                RebuildRouteSearchIndex();
            }
        }

        var parsed = RouteDisplayHelper.Parse(match);
        if (!string.IsNullOrWhiteSpace(parsed.LineCourse))
        {
            SearchQuery = parsed.LineCourse.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(parsed.TripNumber))
        {
            SearchQuery = parsed.TripNumber.Trim();
        }

        ApplyRouteFilter();
        if (!IsRouteVisibleInList(match))
        {
            SearchQuery = string.Empty;
            ApplyRouteFilter();
        }

        if (ListByRouteChain)
        {
            SelectChainTrip(match);
            StatusMessage = $"Fahrt „{match}“ aus Bildfahrplan geöffnet.";
            return true;
        }

        var visible = FilteredRoutes.FirstOrDefault(r => RouteDisplayHelper.RouteKeysMatch(r, match)) ?? match;
        if (!FilteredRoutes.Contains(visible))
        {
            FilteredRoutes.Insert(0, visible);
        }

        SelectedRoute = visible;
        StatusMessage = $"Fahrt „{visible}“ aus Bildfahrplan geöffnet.";
        return true;
    }

    private void RefreshFromEditorCore()
    {
        using var suppressSevAutoSend = SevTftCoordinator.SuppressAutoSend();
        _allRoutes.Clear();
        FilteredRoutes.Clear();
        Stops.Clear();
        SelectedRoute = null;

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            CalendarDays.Clear();
            StatusMessage = "Kein Route-Paket – „Route hinzufügen“ legt ein leeres Paket für den neuen Betrieb an.";
            return;
        }

        var chainNumbersAligned = editor.AlignLinkedChainIdentities();

        foreach (var route in editor.RouteNames)
        {
            _allRoutes.Add(route);
        }

        RebuildRouteSearchIndex();
        ApplyRouteFilter();
        SelectedRoute = FilteredRoutes.FirstOrDefault();
        RefreshStopEditorCatalogs();
        UpdateRouteStatusMessage();
        _sync.AfterRefresh();
        if (chainNumbersAligned)
        {
            _sync.MarkDirty();
            StatusMessage = "Fortlaufende Nummern verknüpfter Fahrten angeglichen – bitte speichern.";
        }

        RebuildCalendar();
    }

    partial void OnSearchQueryChanged(string value) => _searchDebouncer.Schedule();

    public string RouteListTitle =>
        _openedChainRoutes.Count > 0
            ? "Routenschnur"
            : ShowCalendar ? "Maßnahmen" : ListByRouteChain ? "Routenschnüre" : "Routen";

    public string CalendarTitle =>
        _calendarMonth.ToString("MMMM yyyy", CultureInfo.GetCultureInfo("de-DE"));

    public string RouteSearchHint => ListByRouteChain
        ? "Suchen (Name, Auftragsnummer)"
        : "Suchen (Name, Linie/Kurs, Fahrt)";

    public string? RouteListSelection
    {
        get => ListByRouteChain ? _selectedChainHead : SelectedRoute;
        set
        {
            if (ListByRouteChain)
            {
                if (string.Equals(_selectedChainHead, value, StringComparison.Ordinal))
                {
                    return;
                }

                _selectedChainHead = value;
                OnPropertyChanged();
                return;
            }

            if (!string.Equals(SelectedRoute, value, StringComparison.Ordinal))
            {
                SelectedRoute = value;
            }
        }
    }

    public string SelectedRouteListLabel =>
        string.IsNullOrWhiteSpace(SelectedRoute)
            ? "— Keine Route ausgewählt —"
            : RouteDisplayHelper.ToCompactRouteListLabel(
                SelectedRoute,
                AppServices.Routes.Editor?.GetRouteOperatingDays(SelectedRoute));

    public IReadOnlyList<string> TripsInChain(string? headRouteKey)
    {
        if (string.IsNullOrWhiteSpace(headRouteKey) || AppServices.Routes.Editor is not { } editor)
        {
            return [];
        }

        if (_sequenceGroupTrips.Count > 0 &&
            _sequenceGroupTrips.Any(trip => RouteDisplayHelper.RouteKeysMatch(trip, headRouteKey)))
        {
            return _sequenceGroupTrips;
        }

        var chain = RouteChainPlanner.BuildConnectedRouteChain(editor, headRouteKey);
        return chain.Count == 0 ? [headRouteKey] : chain;
    }

    public void SelectChainTrip(string? tripKey)
    {
        if (string.IsNullOrWhiteSpace(tripKey))
        {
            return;
        }

        var resolved = _allRoutes.FirstOrDefault(route => RouteDisplayHelper.RouteKeysMatch(route, tripKey)) ?? tripKey;
        if (!string.Equals(SelectedRoute, resolved, StringComparison.Ordinal))
        {
            SelectedRoute = resolved;
        }
        else
        {
            OnPropertyChanged(nameof(SelectedRouteListLabel));
        }
    }

    public string LabelForListedRoute(string? routeKey)
    {
        if (string.IsNullOrWhiteSpace(routeKey))
        {
            return string.Empty;
        }

        if (ListByRouteChain &&
            _chainLabels.TryGetValue(routeKey, out var chainLabel) &&
            chainLabel.Length > 0)
        {
            return chainLabel;
        }

        if (ListByRouteChain && AppServices.Routes.Editor is { } editor)
        {
            return RouteChainPlanner.FormatChainLabel(editor, routeKey);
        }

        var days = AppServices.Routes.Editor?.GetRouteOperatingDays(routeKey);
        return RouteDisplayHelper.ToCompactRouteListLabel(routeKey, days);
    }

    partial void OnListByRouteChainChanged(bool value)
    {
        OnPropertyChanged(nameof(RouteListTitle));
        OnPropertyChanged(nameof(RouteSearchHint));
        OnPropertyChanged(nameof(SelectedRouteListLabel));
        OnPropertyChanged(nameof(RouteListSelection));
        ApplyRouteFilter();
    }

    [RelayCommand]
    private void ShowIndividualRoutes()
    {
        ClearOpenedChain();
        ShowCalendar = false;
        ListByRouteChain = false;
    }

    [RelayCommand]
    private void ShowRouteChains()
    {
        ClearOpenedChain();
        ShowCalendar = false;
        ListByRouteChain = true;
    }

    [RelayCommand]
    private void ShowRouteCalendar()
    {
        ClearOpenedChain();
        if (!ListByRouteChain)
        {
            ListByRouteChain = true;
        }

        ShowCalendar = true;
        RebuildCalendar();
    }

    [RelayCommand]
    private void ShowPreviousCalendarMonth()
    {
        _calendarMonth = _calendarMonth.AddMonths(-1);
        OnPropertyChanged(nameof(CalendarTitle));
        RebuildCalendar();
    }

    [RelayCommand]
    private void ShowNextCalendarMonth()
    {
        _calendarMonth = _calendarMonth.AddMonths(1);
        OnPropertyChanged(nameof(CalendarTitle));
        RebuildCalendar();
    }

    [RelayCommand]
    private void SelectCalendarMeasure(string? headRouteKey)
    {
        var editor = AppServices.Routes.Editor;
        if (editor is null || string.IsNullOrWhiteSpace(headRouteKey))
        {
            return;
        }

        var resolved = _allRoutes.FirstOrDefault(route =>
                           RouteDisplayHelper.RouteKeysMatch(route, headRouteKey))
                       ?? headRouteKey.Trim();
        var chain = RouteChainPlanner.BuildConnectedRouteChain(editor, resolved);
        _openedChainRoutes = chain.Count == 0 ? [resolved] : chain.ToList();
        OnPropertyChanged(nameof(RouteListTitle));
        ShowCalendar = false;
        if (ListByRouteChain)
        {
            ListByRouteChain = false;
        }
        else
        {
            ApplyRouteFilter();
        }

        var first = _openedChainRoutes[0];
        if (!string.Equals(SelectedRoute, first, StringComparison.Ordinal))
        {
            SelectedRoute = first;
        }

        StatusMessage = _openedChainRoutes.Count == 1
            ? "Routenschnur geöffnet – eine Fahrt."
            : $"Routenschnur geöffnet – {_openedChainRoutes.Count} Fahrten. Links jede Fahrt einzeln wählen.";
    }

    private void ClearOpenedChain()
    {
        if (_openedChainRoutes.Count == 0)
        {
            return;
        }

        _openedChainRoutes = [];
        OnPropertyChanged(nameof(RouteListTitle));
    }

    /// <summary>Name der Schnur gilt sofort für die Fahrt und alle schon verknüpften Folgefahrten.</summary>
    private static void StoreChainIdentity(
        EditableRoutePackage editor,
        string displayKey,
        string? orderNumber,
        int sequenceNumber,
        string? chainName)
    {
        editor.SetRouteChainIdentity(displayKey, orderNumber, sequenceNumber, chainName);
        var chain = RouteChainPlanner.BuildConnectedRouteChain(editor, displayKey);
        foreach (var key in chain)
        {
            if (RouteDisplayHelper.RouteKeysMatch(key, displayKey))
            {
                continue;
            }

            var current = editor.GetRouteChainIdentity(key);
            editor.SetRouteChainIdentity(
                key,
                string.IsNullOrWhiteSpace(current.OrderNumber) ? orderNumber : current.OrderNumber,
                current.SequenceNumber > 0 ? current.SequenceNumber : sequenceNumber,
                chainName);
        }
    }

    partial void OnShowCalendarChanged(bool value)
    {
        OnPropertyChanged(nameof(RouteListTitle));
        if (value)
        {
            RebuildCalendar();
        }
    }

    private void RebuildCalendar()
    {
        CalendarDays.Clear();
        CalendarWeeks.Clear();
        var editor = AppServices.Routes.Editor;
        if (editor is null || !ShowCalendar)
        {
            return;
        }

        var days = RouteChainCalendar.Build(editor, _calendarMonth);
        foreach (var day in days)
        {
            CalendarDays.Add(day);
        }

        foreach (var week in RouteChainCalendar.BuildWeeks(days))
        {
            CalendarWeeks.Add(week);
        }
    }

    private void ApplyRouteFilter()
    {
        var query = SearchQuery.Trim();
        var tokens = string.IsNullOrEmpty(query)
            ? Array.Empty<string>()
            : query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var editor = AppServices.Routes.Editor;
        _sequenceGroupTrips = [];

        List<string> source;
        if (_openedChainRoutes.Count > 0)
        {
            source = _openedChainRoutes.ToList();
            _chainLabels.Clear();
        }
        else if (ListByRouteChain && editor is not null)
        {
            source = RouteChainPlanner.ListChainHeads(editor, _sortedAllRoutes).ToList();
            _chainLabels.Clear();
            foreach (var head in source)
            {
                _chainLabels[head] = RouteChainPlanner.FormatChainLabel(editor, head);
            }
        }
        else
        {
            source = _sortedAllRoutes;
            _chainLabels.Clear();
        }

        List<string> next;
        if (ListByRouteChain &&
            editor is not null &&
            TryParseSequenceSearch(editor, query, out var sequenceNumber))
        {
            var trips = RouteChainPlanner.ListTripsSharingSequence(editor, sequenceNumber);
            _sequenceGroupTrips = trips;
            _chainLabels.Clear();
            if (trips.Count == 0)
            {
                next = [];
            }
            else
            {
                _chainLabels[trips[0]] = RouteChainPlanner.FormatSequenceGroupLabel(trips, sequenceNumber);
                next = [trips[0]];
            }
        }
        else if (tokens.Length == 0)
        {
            next = source;
        }
        else if (ListByRouteChain)
        {
            next = new List<string>(source.Count);
            foreach (var head in source)
            {
                if (ChainMatchesSearch(head, tokens))
                {
                    next.Add(head);
                }
            }
        }
        else
        {
            next = new List<string>(source.Count);
            foreach (var route in source)
            {
                if (RouteMatchesSearchCached(route, tokens))
                {
                    next.Add(route);
                }
            }
        }

        ReplaceFilteredRoutes(next);

        // Während der Suche keine Auto-Auswahl der ersten Treffer-Route – das lud bisher
        // bei jedem Filter-Tick die komplette Haltestellenliste und blockierte das Tippen („R… Pause… E13“).
        if (ListByRouteChain && editor is not null)
        {
            string? head = null;
            if (_sequenceGroupTrips.Count > 0)
            {
                head = !string.IsNullOrWhiteSpace(SelectedRoute) &&
                       _sequenceGroupTrips.Any(trip => RouteDisplayHelper.RouteKeysMatch(trip, SelectedRoute))
                    ? _sequenceGroupTrips[0]
                    : null;
            }
            else if (!string.IsNullOrWhiteSpace(SelectedRoute))
            {
                head = RouteChainPlanner.FindChainHead(editor, source, SelectedRoute);
            }

            if (head is not null && !FilteredRoutes.Contains(head))
            {
                head = null;
            }

            if (!string.Equals(_selectedChainHead, head, StringComparison.Ordinal))
            {
                _selectedChainHead = head;
                OnPropertyChanged(nameof(RouteListSelection));
            }

            if (head is null && SelectedRoute is not null)
            {
                SelectedRoute = null;
            }
        }
        else
        {
            if (_selectedChainHead is not null)
            {
                _selectedChainHead = null;
                OnPropertyChanged(nameof(RouteListSelection));
            }

            if (SelectedRoute is not null && !FilteredRoutes.Contains(SelectedRoute))
            {
                SelectedRoute = null;
            }
            else
            {
                OnPropertyChanged(nameof(RouteListSelection));
            }
        }

        OnPropertyChanged(nameof(SelectedRouteListLabel));
        UpdateRouteStatusMessage();
    }

    private bool IsRouteVisibleInList(string? routeKey)
    {
        if (string.IsNullOrWhiteSpace(routeKey))
        {
            return false;
        }

        if (FilteredRoutes.Contains(routeKey) ||
            FilteredRoutes.Any(route => RouteDisplayHelper.RouteKeysMatch(route, routeKey)))
        {
            return true;
        }

        if (!ListByRouteChain || AppServices.Routes.Editor is not { } editor)
        {
            return false;
        }

        if (_sequenceGroupTrips.Any(trip => RouteDisplayHelper.RouteKeysMatch(trip, routeKey)))
        {
            return true;
        }

        var head = RouteChainPlanner.FindChainHead(editor, FilteredRoutes.ToList(), routeKey);
        return head is not null && FilteredRoutes.Contains(head);
    }

    private static bool TryParseSequenceSearch(EditableRoutePackage editor, string query, out int sequenceNumber)
    {
        sequenceNumber = 0;
        var text = query.Trim();
        if (text.Length == 0 || text.Any(character => !char.IsDigit(character)))
        {
            return false;
        }

        if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out sequenceNumber) ||
            sequenceNumber <= 0)
        {
            return false;
        }

        var number = sequenceNumber;
        return editor.RouteNames.Any(route => editor.GetRouteChainIdentity(route).SequenceNumber == number);
    }

    private bool ChainMatchesSearch(string head, string[] tokens)
    {
        _chainLabels.TryGetValue(head, out var label);
        label ??= string.Empty;
        if (tokens.All(token => label.Contains(token, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return false;
        }

        var blob = label;
        foreach (var member in RouteChainPlanner.BuildConnectedRouteChain(editor, head))
        {
            if (!_routeSearchHaystack.TryGetValue(member, out var haystack))
            {
                haystack = BuildRouteSearchHaystack(member);
                _routeSearchHaystack[member] = haystack;
            }

            blob = blob + " " + haystack;
        }

        return tokens.All(token => blob.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private void ReplaceFilteredRoutes(IReadOnlyList<string> next)
    {
        if (FilteredRoutes.Count == next.Count)
        {
            var same = true;
            for (var i = 0; i < next.Count; i++)
            {
                if (!string.Equals(FilteredRoutes[i], next[i], StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                return;
            }
        }

        _filteredRoutes.ReplaceAll(next);
    }

    private bool RouteMatchesSearchCached(string routeKey, string[] tokens)
    {
        if (!_routeSearchHaystack.TryGetValue(routeKey, out var haystack))
        {
            haystack = BuildRouteSearchHaystack(routeKey);
            _routeSearchHaystack[routeKey] = haystack;
        }

        return tokens.All(token => haystack.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildRouteSearchHaystack(string routeKey)
    {
        var definition = RouteDisplayHelper.Parse(routeKey);
        var days = AppServices.Routes.Editor?.GetRouteOperatingDays(routeKey);
        return string.Join(' ',
            routeKey,
            definition.Name,
            definition.LineCourse,
            definition.TripNumber,
            definition.PassengerDisplayLine,
            RouteDisplayHelper.ToCompactRouteListLabel(routeKey, days),
            AppServices.Routes.Editor?.GetRouteChainIdentity(routeKey).Name,
            AppServices.Routes.Editor?.GetRouteChainIdentity(routeKey).OrderNumber,
            AppServices.Routes.Editor?.GetRouteChainIdentity(routeKey).SequenceNumber.ToString());
    }

    private void RebuildRouteSearchIndex()
    {
        _routeSearchHaystack.Clear();
        foreach (var route in _allRoutes)
        {
            _routeSearchHaystack[route] = BuildRouteSearchHaystack(route);
        }

        _sortedAllRoutes = RouteDisplayHelper.SortRoutesByLineCourseAndTrip(_allRoutes);
    }

    private void UpdateRouteStatusMessage()
    {
        if (AppServices.Routes.Editor is null)
        {
            return;
        }

        var total = _allRoutes.Count;
        var filtered = FilteredRoutes.Count;
        var query = SearchQuery.Trim();
        StatusMessage = string.IsNullOrEmpty(query)
            ? $"{total} Route(n) geladen."
            : $"{filtered} von {total} Route(n) – Suche: „{query}“";
    }

    private void ReloadRoutesList(string? selectRouteKey)
    {
        using var suppressSevAutoSend = SevTftCoordinator.SuppressAutoSend();
        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return;
        }

        _allRoutes.Clear();
        foreach (var route in editor.RouteNames)
        {
            _allRoutes.Add(route);
        }

        RebuildRouteSearchIndex();
        ApplyRouteFilter();
        RefreshStopEditorCatalogs();

        if (!string.IsNullOrWhiteSpace(selectRouteKey) && IsRouteVisibleInList(selectRouteKey))
        {
            if (ListByRouteChain)
            {
                SelectChainTrip(selectRouteKey);
            }
            else
            {
                SelectedRoute = selectRouteKey;
            }
        }
        else if (SelectedRoute is null || !IsRouteVisibleInList(SelectedRoute))
        {
            SelectedRoute = FilteredRoutes.FirstOrDefault();
        }
        else
        {
            ReloadStopsForSelectedRoute();
        }

        UpdateRouteStatusMessage();
    }

    /// <summary>
    /// Übernimmt die sichtbare Haltestellenliste in den Editor, damit die Fahrplanerstellung aktuelle Zeiten nutzt.
    /// </summary>
    private void PrepareEditorForAutoSchedule(EditableRoutePackage editor)
    {
        if (!string.IsNullOrWhiteSpace(SelectedRoute) && Stops.Count > 0)
        {
            editor.ReplaceStopsForRoute(SelectedRoute, Stops);
        }
    }

    public void ReloadStopsForSelectedRoute()
    {
        Stops.Clear();
        SelectedStop = null;
        if (string.IsNullOrWhiteSpace(SelectedRoute))
        {
            RemoveSelectedStopCommand.NotifyCanExecuteChanged();
            NotifyMoveStopCommandsCanExecute();
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return;
        }

        foreach (var stop in editor.GetStops(SelectedRoute))
        {
            Stops.Add(stop);
        }

        RefreshStopTimeOrderWarnings(showDialog: false);
        RemoveSelectedStopCommand.NotifyCanExecuteChanged();
        ShiftAllStopTimesEarlierCommand.NotifyCanExecuteChanged();
        ShiftAllStopTimesLaterCommand.NotifyCanExecuteChanged();
        NotifyMoveStopCommandsCanExecute();
    }

    /// <summary>Nach Haltestellen-Dialog: Liste und Zielauswahl aus dem Editor neu laden.</summary>
    public void RefreshStopAfterEdit(RouteStopItem stop)
    {
        var plannerCode = stop.PlannerStopCode;
        var route = SelectedRoute;
        ReloadStopsForSelectedRoute();
        if (string.IsNullOrWhiteSpace(route))
        {
            return;
        }

        SelectedStop = Stops.FirstOrDefault(item =>
            string.Equals(item.PlannerStopCode, plannerCode, StringComparison.Ordinal))
            ?? Stops.FirstOrDefault(item => ReferenceEquals(item, stop));
        NotifyStopEditorStateChanged();
    }

    partial void OnRouteOperatingDaysDisplayChanged(string value)
    {
        OnPropertyChanged(nameof(HasRouteOperatingDaysDisplay));
    }

    partial void OnRouteDateRangeDisplayChanged(string value)
    {
        OnPropertyChanged(nameof(HasRouteDateRangeDisplay));
    }

    partial void OnRouteOperatingDatesDisplayChanged(string value)
    {
        OnPropertyChanged(nameof(HasRouteOperatingDatesDisplay));
    }

    partial void OnRouteDateFromChanged(string value)
    {
        if (_suppressDateRangeSync)
        {
            return;
        }

        PersistRouteDateRangeFromSelection();
    }

    partial void OnRouteDateToChanged(string value)
    {
        if (_suppressDateRangeSync)
        {
            return;
        }

        PersistRouteDateRangeFromSelection();
    }

    partial void OnRouteOperatingDatesTextChanged(string value)
    {
        if (_suppressOperatingDatesSync)
        {
            return;
        }

        PersistRouteOperatingDatesFromSelection();
    }

    partial void OnIsRouteSettingsExpandedChanged(bool value) =>
        OnPropertyChanged(nameof(RouteSettingsButtonLabel));

    [RelayCommand]
    private void ToggleRouteSettings() => IsRouteSettingsExpanded = !IsRouteSettingsExpanded;

    partial void OnRouteInteriorDisplayDestinationChanged(string value)
    {
        if (_suppressInteriorDestinationSync)
        {
            return;
        }

        PersistRouteInteriorDisplayDestinationFromSelection();
    }

    partial void OnRouteInteriorHintChanged(string value)
    {
        if (_suppressInteriorHintSync)
        {
            return;
        }

        PersistRouteInteriorHintFromSelection();
    }

    partial void OnRouteAnnouncementVoiceChanged(string value)
    {
        if (_suppressAnnouncementVoiceSync)
        {
            return;
        }

        // Die Auswahlliste setzt beim Neuzeichnen kurz leer. Das darf Stimme 2 nicht löschen.
        if (string.IsNullOrWhiteSpace(value) ||
            !AnnouncementVoiceChoices.Contains(value, StringComparer.Ordinal))
        {
            LoadRouteAnnouncementVoiceForSelection(SelectedRoute);
            return;
        }

        PersistRouteAnnouncementVoiceFromSelection();
    }

    partial void OnRouteItcsRouteListEnabledChanged(bool value)
    {
        if (_suppressItcsRouteListSync)
        {
            return;
        }

        PersistRouteItcsRouteListFromSelection();
    }

    partial void OnRouteMainDeviceOnlyChanged(bool value)
    {
        if (_suppressMainDeviceOnlySync)
        {
            return;
        }

        PersistRouteMainDeviceOnlyFromSelection();
    }

    partial void OnSelectedRouteChanged(string? value)
    {
        OnPropertyChanged(nameof(SelectedRouteListLabel));
        if (ListByRouteChain)
        {
            string? head = null;
            if (!string.IsNullOrWhiteSpace(value) && AppServices.Routes.Editor is { } chainEditor)
            {
                head = RouteChainPlanner.FindChainHead(chainEditor, _sortedAllRoutes, value);
            }

            if (!string.Equals(_selectedChainHead, head, StringComparison.Ordinal))
            {
                _selectedChainHead = head;
                OnPropertyChanged(nameof(RouteListSelection));
            }
        }
        else
        {
            OnPropertyChanged(nameof(RouteListSelection));
        }

        SevTftCoordinator.NotifyRouteOpened(value, autoSend: !SevTftCoordinator.IsAutoSendSuppressed);

        if (!_keepRouteSettingsExpandedOnRouteChange)
        {
            IsRouteSettingsExpanded = false;
        }

        EditRouteCommand.NotifyCanExecuteChanged();
        CopyNavigationDataCommand.NotifyCanExecuteChanged();
        LinkRouteChangeCommand.NotifyCanExecuteChanged();
        Stops.Clear();
        SelectedStop = null;
        LoadRouteOperatingDaysForSelection(value);
        LoadRouteSchoolHolidayForSelection(value);
        LoadRouteDateRangeForSelection(value);
        LoadRouteOperatingDatesForSelection(value);
        LoadRouteInteriorDisplayDestinationForSelection(value);
        LoadRouteInteriorHintForSelection(value);
        LoadRouteAnnouncementVoiceForSelection(value);
        LoadRouteItcsRouteListForSelection(value);
        LoadRouteMainDeviceOnlyForSelection(value);
        RefreshTrunks();
        if (string.IsNullOrWhiteSpace(value))
        {
            RemoveSelectedStopCommand.NotifyCanExecuteChanged();
            ShiftAllStopTimesEarlierCommand.NotifyCanExecuteChanged();
            ShiftAllStopTimesLaterCommand.NotifyCanExecuteChanged();
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            RemoveSelectedStopCommand.NotifyCanExecuteChanged();
            ShiftAllStopTimesEarlierCommand.NotifyCanExecuteChanged();
            ShiftAllStopTimesLaterCommand.NotifyCanExecuteChanged();
            NotifyMoveStopCommandsCanExecute();
            return;
        }

        foreach (var stop in editor.GetStops(value))
        {
            Stops.Add(stop);
        }

        RemoveSelectedStopCommand.NotifyCanExecuteChanged();
        ShiftAllStopTimesEarlierCommand.NotifyCanExecuteChanged();
        ShiftAllStopTimesLaterCommand.NotifyCanExecuteChanged();
        LinkRouteChangeCommand.NotifyCanExecuteChanged();
        NotifyMoveStopCommandsCanExecute();
    }

    partial void OnSelectedStopChanged(RouteStopItem? value)
    {
        RemoveSelectedStopCommand.NotifyCanExecuteChanged();
        NotifyMoveStopCommandsCanExecute();
        if (_suppressSelectedStopSideEffects)
        {
            return;
        }

        SyncSelectedStopVrrStopIdFromStop();
        ReloadRouteChangeDatedTargets();
        NotifyStopEditorStateChanged();
    }

    private void NotifyMoveStopCommandsCanExecute()
    {
        MoveSelectedStopUpCommand.NotifyCanExecuteChanged();
        MoveSelectedStopDownCommand.NotifyCanExecuteChanged();
    }

    public void CommitChangesIfDirty()
    {
        if (!_sync.HasPendingChanges)
        {
            return;
        }

        // Debounce-Tick nicht blockieren (Haltestellen-Dialog soll sofort schließen)
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            CommitChanges();
            return;
        }

        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(CommitChanges));
    }

    /// <summary>
    /// Änderung ist schon in der Oberfläche. Speichern läuft danach, damit der Klick nicht stehen bleibt.
    /// </summary>
    private void QueueCommit()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            CommitChanges();
            return;
        }

        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(CommitChanges));
    }

    public void CommitChanges()
    {
        if (AppServices.Routes.Editor is null)
        {
            return;
        }

        PersistRouteDateRangeFromSelection();
        var previousRouteKey = SelectedRoute;
        var routeKey = SyncSelectedRouteOperatingDaysToEditor();
        if (!string.IsNullOrWhiteSpace(routeKey))
        {
            SelectedRoute = routeKey;
            if (!string.Equals(previousRouteKey, routeKey, StringComparison.Ordinal))
            {
                ReloadRoutesList(routeKey);
            }
        }

        if (_needsStopTemplateEnrich)
        {
            EnrichStopTemplatesFromRoutes(AppServices.Routes.Editor);
            _needsStopTemplateEnrich = false;
        }

        // Haltestellen/Routen-Felder: Audio in JSON belassen (Rebuild nur bei Ansagen-/Kartei-Saves).
        AppServices.Routes.ApplyEditorChanges("routes", rebuildEmbeddedMedia: false);
        StatusMessage = $"{_allRoutes.Count} Route(n) – lokal gespeichert.";
        SaveButtonIsSuccess = true;
        _ = ShowSaveButtonSuccessFeedbackAsync();
        _sync.AfterCommit();
    }

    private async Task ShowSaveButtonSuccessFeedbackAsync()
    {
        _saveButtonFeedbackCts?.Cancel();
        _saveButtonFeedbackCts?.Dispose();
        _saveButtonFeedbackCts = new CancellationTokenSource();
        var token = _saveButtonFeedbackCts.Token;

        try
        {
            await Task.Delay(SaveSuccessFeedbackMs, token).ConfigureAwait(true);
            SaveButtonIsSuccess = false;
        }
        catch (TaskCanceledException)
        {
            // neuer Speichervorgang oder Bearbeitung hat Feedback zurückgesetzt
        }
    }

    private void CancelSaveButtonSuccessFeedback()
    {
        _saveButtonFeedbackCts?.Cancel();
        _saveButtonFeedbackCts?.Dispose();
        _saveButtonFeedbackCts = null;
        SaveButtonIsSuccess = false;
    }

    private static void EnrichStopTemplatesFromRoutes(EditableRoutePackage? editor)
    {
        if (editor is null || editor.StopTemplates.Count == 0)
        {
            return;
        }

        var templates = editor.StopTemplates.ToList();
        var merge = StopTemplateRouteMerger.MergeAllRouteStops(templates, editor);
        if (merge.Enriched > 0)
        {
            editor.ReplaceStopTemplates(templates);
        }
    }

    [RelayCommand]
    private void AddRoute()
    {
        if (!AppServices.Routes.EnsureEmptyPackageIfNeeded())
        {
            StatusMessage = "Leeres Route-Paket konnte nicht angelegt werden.";
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            StatusMessage = "Kein Route-Paket geladen.";
            return;
        }

        var owner = Application.Current?.MainWindow;
        var dialog = new AddRouteDialog(editor) { Owner = owner };
        if (dialog.ShowDialog() != true || dialog.ResultDefinition is null)
        {
            return;
        }

        if (!editor.TryAddRoute(
                dialog.ResultDefinition,
                dialog.ResultOperatingDays,
                dialog.CopyStopsFromRouteKey,
                out var displayKey,
                out var error,
                dialog.ResultItcsRouteListEnabled,
                dialog.ResultMainDeviceOnly,
                dialog.ResultDateRange,
                dialog.ResultOperatingDates,
                dialog.ResultSchoolHolidayMode))
        {
            StatusMessage = error ?? "Route konnte nicht angelegt werden.";
            return;
        }

        StoreChainIdentity(editor, displayKey, dialog.ResultOrderNumber, dialog.ResultSequenceNumber, dialog.ResultChainName);
        _sync.MarkDirty();
        _needsStopTemplateEnrich = true;
        RefreshFromEditor();
        SelectedRoute = displayKey;
        StatusMessage = dialog.CopyStopsFromRouteKey is null
            ? $"Route „{displayKey}“ hinzugefügt."
            : $"Route „{displayKey}“ angelegt (Haltestellen kopiert).";
        QueueCommit();
    }

    [RelayCommand(CanExecute = nameof(CanEditSelectedRoute))]
    private void EditRoute()
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            StatusMessage = "Kein Route-Paket geladen.";
            return;
        }

        var owner = Application.Current?.MainWindow;
        var dialog = new AddRouteDialog(editor, editingRouteKey: SelectedRoute) { Owner = owner };
        if (dialog.ShowDialog() != true || dialog.ResultDefinition is null)
        {
            return;
        }

        if (!editor.TryUpdateRoute(
                SelectedRoute,
                dialog.ResultDefinition,
                dialog.ResultOperatingDays,
                dialog.ResultItcsRouteListEnabled,
                dialog.ResultMainDeviceOnly,
                out var displayKey,
                out var error,
                dialog.ResultDateRange,
                dialog.ResultOperatingDates,
                dialog.ResultSchoolHolidayMode))
        {
            StatusMessage = error ?? "Route konnte nicht gespeichert werden.";
            return;
        }

        StoreChainIdentity(editor, displayKey, dialog.ResultOrderNumber, dialog.ResultSequenceNumber, dialog.ResultChainName);
        _sync.MarkDirty();
        RefreshFromEditor();
        SelectedRoute = displayKey;
        StatusMessage = $"Route „{displayKey}“ gespeichert.";
        QueueCommit();
    }

    private bool CanEditSelectedRoute() => !string.IsNullOrWhiteSpace(SelectedRoute);

    [RelayCommand]
    private void RemoveRoute()
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var removed = SelectedRoute;
        var editor = AppServices.Routes.Editor;
        editor?.RemoveRoute(removed);
        _sync.MarkDirty();

        var stillThere = editor?.RouteNames.ToHashSet(StringComparer.Ordinal) ?? [];
        _allRoutes.RemoveAll(route => !stillThere.Contains(route));
        if (ListByRouteChain)
        {
            RebuildRouteSearchIndex();
            ApplyRouteFilter();
            if (!IsRouteVisibleInList(SelectedRoute))
            {
                SelectedRoute = FilteredRoutes.FirstOrDefault();
            }

            CancelSaveButtonSuccessFeedback();
            StatusMessage = $"Route entfernt. {_allRoutes.Count} Route(n) – speichern…";
            SchedulePersist();
            return;
        }

        var removedIndex = FilteredRoutes.IndexOf(removed);
        for (var i = FilteredRoutes.Count - 1; i >= 0; i--)
        {
            if (stillThere.Contains(FilteredRoutes[i]))
            {
                continue;
            }

            _routeSearchHaystack.Remove(FilteredRoutes[i]);
            FilteredRoutes.RemoveAt(i);
        }

        _sortedAllRoutes = RouteDisplayHelper.SortRoutesByLineCourseAndTrip(_allRoutes);
        if (FilteredRoutes.Count == 0)
        {
            SelectedRoute = null;
        }
        else if (!stillThere.Contains(removed))
        {
            var nextIndex = removedIndex < 0
                ? 0
                : Math.Min(removedIndex, FilteredRoutes.Count - 1);
            SelectedRoute = FilteredRoutes[nextIndex];
        }

        CancelSaveButtonSuccessFeedback();
        StatusMessage = $"Route entfernt. {_allRoutes.Count} Route(n) – speichern…";
        SchedulePersist();
    }

    [RelayCommand]
    private void AddStop()
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        AppServices.Routes.Editor?.AddStop(SelectedRoute);
        OnSelectedRouteChanged(SelectedRoute);
        _sync.MarkDirty();
        _needsStopTemplateEnrich = true;
        QueueCommit();
    }

    [RelayCommand]
    private void AddStopFromLibrary()
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute))
        {
            StatusMessage = "Bitte zuerst eine Route auswählen.";
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            StatusMessage = "Kein Route-Paket geladen.";
            return;
        }

        var templates = editor.StopTemplates
            .Where(t => t.HasPersistableContent())
            .ToList();
        if (templates.Count == 0)
        {
            StatusMessage = "Keine Haltestellen in der Kartei – bitte unter „Haltestellen“ anlegen.";
            return;
        }

        var owner = Application.Current?.MainWindow;
        var dialog = new PickStopFromLibraryDialog(templates) { Owner = owner };
        if (dialog.ShowDialog() != true || dialog.SelectedTemplate is null)
        {
            return;
        }

        editor.AddStopFromTemplate(SelectedRoute, dialog.SelectedTemplate);
        OnSelectedRouteChanged(SelectedRoute);
        _sync.MarkDirty();
        _needsStopTemplateEnrich = true;
        QueueCommit();
        StatusMessage = $"„{dialog.SelectedTemplate.StopNameItcs}“ aus Kartei eingefügt.";
        TryPromptNavReuse();
    }

    [RelayCommand]
    private void OfferNavReuse()
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute))
        {
            StatusMessage = "Bitte zuerst eine Route auswählen.";
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            StatusMessage = "Kein Route-Paket geladen.";
            return;
        }

        var owner = Application.Current?.MainWindow;
        if (RoutePathNavReusePrompt.TryOffer(owner, editor, SelectedRoute, out var edges))
        {
            _sync.MarkDirty();
            QueueCommit();
            var warning = RoutePathDraftIntegrity.FormatWarning(
                RoutePathDraftIntegrity.EvaluatePackageRoute(editor.PackageRoot, SelectedRoute));
            StatusMessage = warning is null
                ? $"Navidaten übernommen ({edges} Verbindungen)."
                : $"Navidaten übernommen ({edges} Verbindungen). {warning}";
            if (warning is not null)
            {
                SmartConfirmDialog.ShowInfo(
                    Application.Current?.MainWindow,
                    "Fahrweg-Prüfung",
                    warning + "\n\nBitte Fahrweg-Editor öffnen, bereinigen und neu snappen, bevor Sie an Fahrzeuge senden.",
                    width: 560);
            }

            return;
        }

        StatusMessage = "Keine passenden Navidaten in anderen Routen gefunden.";
    }

    private void TryPromptNavReuse()
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return;
        }

        var owner = Application.Current?.MainWindow;
        if (RoutePathNavReusePrompt.TryOffer(owner, editor, SelectedRoute, out var edges))
        {
            _sync.MarkDirty();
            QueueCommit();
            var warning = RoutePathDraftIntegrity.FormatWarning(
                RoutePathDraftIntegrity.EvaluatePackageRoute(editor.PackageRoot, SelectedRoute));
            StatusMessage = warning is null
                ? $"Navidaten übernommen ({edges} Verbindungen) – kein erneutes Snappen nötig."
                : $"Navidaten übernommen ({edges} Verbindungen). {warning}";
            if (warning is not null)
            {
                SmartConfirmDialog.ShowInfo(
                    Application.Current?.MainWindow,
                    "Fahrweg-Prüfung",
                    warning + "\n\nBitte Fahrweg-Editor öffnen, bereinigen und neu snappen, bevor Sie an Fahrzeuge senden.",
                    width: 560);
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanRemoveSelectedStop))]
    private void RemoveSelectedStop()
    {
        if (SelectedStop is null)
        {
            return;
        }

        RemoveStop(SelectedStop);
        SelectedStop = null;
    }

    private bool CanRemoveSelectedStop() => SelectedStop is not null;

    [RelayCommand(CanExecute = nameof(CanMoveSelectedStopUp))]
    private void MoveSelectedStopUp() => MoveSelectedStop(-1);

    [RelayCommand(CanExecute = nameof(CanMoveSelectedStopDown))]
    private void MoveSelectedStopDown() => MoveSelectedStop(1);

    private bool CanMoveSelectedStopUp() =>
        SelectedStop is not null && Stops.IndexOf(SelectedStop) > 0;

    private bool CanMoveSelectedStopDown()
    {
        if (SelectedStop is null)
        {
            return false;
        }

        var index = Stops.IndexOf(SelectedStop);
        return index >= 0 && index < Stops.Count - 1;
    }

    private void MoveSelectedStop(int direction)
    {
        if (SelectedStop is null || string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null || !editor.TryMoveStop(SelectedRoute, SelectedStop, direction))
        {
            return;
        }

        var index = Stops.IndexOf(SelectedStop);
        if (index < 0)
        {
            return;
        }

        Stops.Move(index, index + direction);
        CancelSaveButtonSuccessFeedback();
        _sync.MarkDirty();
        SchedulePersist();
        var movedMessage = direction < 0
            ? $"„{SelectedStop.Name}“ nach oben verschoben."
            : $"„{SelectedStop.Name}“ nach unten verschoben.";
        if (!RefreshStopTimeOrderWarnings(showDialog: false))
        {
            StatusMessage = movedMessage;
        }

        NotifyMoveStopCommandsCanExecute();
    }

    [RelayCommand]
    private void RemoveStop(RouteStopItem? stop)
    {
        if (stop is null || string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var name = string.IsNullOrWhiteSpace(stop.Name) ? "Haltestelle" : stop.Name.Trim();
        AppServices.Routes.Editor?.RemoveStop(SelectedRoute, stop);
        Stops.Remove(stop);
        if (ReferenceEquals(SelectedStop, stop))
        {
            SelectedStop = null;
        }

        CancelSaveButtonSuccessFeedback();
        _sync.MarkDirty();
        // Kein Kartei-Enrich beim Löschen – nur verzögert speichern (kein Full-Sync pro ✕)
        SchedulePersist();
        if (!RefreshStopTimeOrderWarnings(showDialog: false))
        {
            StatusMessage = $"„{name}“ aus Route entfernt.";
        }

        RemoveSelectedStopCommand.NotifyCanExecuteChanged();
        NotifyMoveStopCommandsCanExecute();
    }

    [RelayCommand]
    private void SaveChanges()
    {
        if (AppServices.Routes.Editor is null)
        {
            StatusMessage = "Nichts zu speichern.";
            return;
        }

        // Offenen Debounce verwerfen – einmalig speichern (kein Doppel-Sync)
        _persistDebouncer.Cancel();
        StatusMessage = "Speichern…";
        QueueCommit();
        // CommitChanges setzt StatusMessage auf „gespeichert“ – Warnung danach erneut setzen.
        RefreshStopTimeOrderWarnings(showDialog: true);
    }

    /// <summary>true, wenn die Haltestelle in der Liste eine rückwärts springende Uhrzeit hat.</summary>
    public bool HasStopTimeOrderWarning(RouteStopItem? stop)
    {
        if (stop is null)
        {
            return false;
        }

        var index = Stops.IndexOf(stop);
        return index >= 0 && _stopTimeOrderWarningIndices.Contains(index);
    }

    /// <summary>
    /// Prüft rückwärts springende Haltestellenzeiten.
    /// </summary>
    /// <returns>true, wenn mindestens eine Warnung gesetzt wurde.</returns>
    public bool RefreshStopTimeOrderWarnings(bool showDialog)
    {
        var issues = RouteStopTimeOrder.FindIssues(Stops);
        _stopTimeOrderWarningIndices.Clear();
        foreach (var issue in issues)
        {
            _stopTimeOrderWarningIndices.Add(issue.Index);
        }

        HasAnyStopTimeOrderWarning = issues.Count > 0;
        StopTimeOrderWarningText = HasAnyStopTimeOrderWarning
            ? RouteStopTimeOrder.FormatWarningMessage(issues)
            : string.Empty;
        StopTimeOrderWarningTick++;

        if (!HasAnyStopTimeOrderWarning)
        {
            return false;
        }

        StatusMessage = StopTimeOrderWarningText;
        if (showDialog)
        {
            var owner = Application.Current?.MainWindow;
            if (owner is not null)
            {
                SmartConfirmDialog.ShowInfo(owner, "Uhrzeit-Reihenfolge", StopTimeOrderWarningText);
            }
        }

        return true;
    }

    /// <summary>Nach Zeit-Änderung einer Haltestelle: Warnung, falls sie vor der vorherigen liegt.</summary>
    public void NotifyStopTimeEdited(RouteStopItem? stop)
    {
        var showDialog = stop is not null && RouteStopTimeOrder.HasIssueForStop(Stops, stop);
        RefreshStopTimeOrderWarnings(showDialog);
    }

    [RelayCommand(CanExecute = nameof(CanShiftAllStopTimes))]
    private void ShiftAllStopTimesEarlier() => ShiftAllStopTimesByMinutes(-1);

    [RelayCommand(CanExecute = nameof(CanShiftAllStopTimes))]
    private void ShiftAllStopTimesLater() => ShiftAllStopTimesByMinutes(1);

    private bool CanShiftAllStopTimes() =>
        !string.IsNullOrWhiteSpace(SelectedRoute) &&
        Stops.Any(s => !s.IsWaypoint && !string.IsNullOrWhiteSpace(s.Time));

    private void ShiftAllStopTimesByMinutes(int deltaMinutes)
    {
        if (!CanShiftAllStopTimes())
        {
            return;
        }

        var changed = RouteScheduleTimeCalculator.ShiftAllStopTimes(Stops, deltaMinutes);
        if (changed == 0)
        {
            StatusMessage = "Keine gültigen Haltestellenzeiten zum Verschieben.";
            return;
        }

        // ObservableCollection-Items: Time-Property ändert sich – Liste neu binden.
        var selected = SelectedStop;
        var snapshot = Stops.ToList();
        Stops.Clear();
        foreach (var stop in snapshot)
        {
            Stops.Add(stop);
        }

        if (selected is not null && Stops.Contains(selected))
        {
            SelectedStop = selected;
        }

        _sync.MarkDirty();
        RefreshStopTimeOrderWarnings(showDialog: false);
        ShiftAllStopTimesEarlierCommand.NotifyCanExecuteChanged();
        ShiftAllStopTimesLaterCommand.NotifyCanExecuteChanged();
        var direction = deltaMinutes < 0 ? "früher" : "später";
        StatusMessage =
            $"{changed} Haltestellenzeit(en) um {Math.Abs(deltaMinutes)} Min. {direction} – bitte „Speichern“.";
    }

    [RelayCommand]
    private void ShowAutoSchedule()
    {
        var owner = Application.Current?.MainWindow;
        var choice = FahrplanActionDialog.Show(owner, canCopyTravelSegment: !string.IsNullOrWhiteSpace(SelectedRoute));
        if (choice == FahrplanActionChoice.Cancel)
        {
            return;
        }

        if (choice == FahrplanActionChoice.OpenHtml)
        {
            ExportScheduleHtml();
            return;
        }

        if (choice == FahrplanActionChoice.CopyTravelSegment)
        {
            CopyTravelSegmentToNewRoute(owner);
            return;
        }

        if (choice == FahrplanActionChoice.UmlaufImport)
        {
            ShowUmlaufImport(owner);
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            StatusMessage = "Kein Route-Paket geladen.";
            return;
        }

        PrepareEditorForAutoSchedule(editor);

        if (AutoSchedulePlanner.GetSortedTemplateRoutes(editor).Count == 0)
        {
            StatusMessage = "Keine Routen als Vorlage verfügbar.";
            return;
        }

        try
        {
            var dialog = new AutoScheduleDialog(editor, SelectedRoute) { Owner = owner };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            _sync.MarkDirty();
            ReloadRoutesList(dialog.CreatedFirstRouteKey);
            QueueCommit();
            StatusMessage = "Fahrplan erfolgreich erstellt.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Fahrplan fehlgeschlagen: {ex.Message}";
        }
    }

    private void ShowUmlaufImport(Window? owner)
    {
        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            StatusMessage = "Kein Route-Paket geladen.";
            return;
        }

        PrepareEditorForAutoSchedule(editor);

        if (UmlaufImportPlanner.GetSortedTemplateRoutes(editor).Count == 0)
        {
            StatusMessage = "Keine Routen als Vorlage verfügbar.";
            return;
        }

        try
        {
            var dialog = new UmlaufImportDialog(editor, this, SelectedRoute) { Owner = owner };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            _sync.MarkDirty();
            _needsStopTemplateEnrich = true;
            ReloadRoutesList(dialog.CreatedFirstRouteKey);
            QueueCommit();
            var linkPart = dialog.LinkedRouteChangeCount > 0
                ? $", {dialog.LinkedRouteChangeCount} Routenwechsel verknüpft"
                : string.Empty;
            var warn = dialog.Warnings.Count > 0
                ? $" ({string.Join("; ", dialog.Warnings.Take(3))})"
                : string.Empty;
            StatusMessage = $"{dialog.CreatedCount} Umlauf-Fahrt(en) importiert{linkPart}.{warn}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Umlauf-Import fehlgeschlagen: {ex.Message}";
        }
    }

    private void CopyTravelSegmentToNewRoute(Window? owner)
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute))
        {
            StatusMessage = "Bitte zuerst eine Route auswählen.";
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            StatusMessage = "Kein Route-Paket geladen.";
            return;
        }

        // Aktuelle UI-Zeiten in den Editor übernehmen, falls noch nicht gespeichert.
        if (Stops.Count > 0)
        {
            editor.ReplaceStopsForRoute(SelectedRoute, Stops);
        }

        var sourceStops = editor.GetStops(SelectedRoute).ToList();
        if (sourceStops.Count == 0)
        {
            StatusMessage = "Die ausgewählte Route hat keine Haltestellen.";
            return;
        }

        var travelMinutes = RouteTravelTimeLearner.BuildTypicalMinutes(editor.StopsByRoute.Values);
        var copyDialog = new FahrbereichCopyDialog(
            sourceStops,
            editor.StopTemplates.ToList(),
            SelectedRoute,
            travelMinutes)
        {
            Owner = owner
        };
        if (copyDialog.ShowDialog() != true || copyDialog.ResultStops.Count == 0)
        {
            return;
        }

        var addDialog = new AddRouteDialog(editor) { Owner = owner };
        if (addDialog.ShowDialog() != true || addDialog.ResultDefinition is null)
        {
            return;
        }

        if (!editor.TryAddRoute(
                addDialog.ResultDefinition,
                addDialog.ResultOperatingDays,
                copyStopsFromRouteKey: null,
                out var displayKey,
                out var error,
                addDialog.ResultItcsRouteListEnabled,
                addDialog.ResultMainDeviceOnly,
                addDialog.ResultDateRange,
                addDialog.ResultOperatingDates,
                addDialog.ResultSchoolHolidayMode))
        {
            StatusMessage = error ?? "Route konnte nicht angelegt werden.";
            return;
        }

        StoreChainIdentity(editor, displayKey, addDialog.ResultOrderNumber, addDialog.ResultSequenceNumber, addDialog.ResultChainName);

        var clonedStops = copyDialog.ResultStops
            .Select(s =>
            {
                var clone = s.Clone();
                clone.RouteName = displayKey;
                return clone;
            })
            .ToList();
        editor.ReplaceStopsForRoute(displayKey, clonedStops);

        _sync.MarkDirty();
        _needsStopTemplateEnrich = true;
        RefreshFromEditor();
        SelectedRoute = displayKey;
        StatusMessage = $"Route „{displayKey}“ angelegt ({clonedStops.Count} Haltestelle(n) aus Fahrbereich).";
        QueueCommit();
    }

    [RelayCommand(CanExecute = nameof(CanCopyNavigationDataForSelectedRoute))]
    private void CopyNavigationData()
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            StatusMessage = "Kein Route-Paket geladen.";
            return;
        }

        if (!editor.TryCopyNavigationDataFromAutoScheduleSource(SelectedRoute, out var error))
        {
            StatusMessage = error ?? "Navidaten konnten nicht kopiert werden.";
            return;
        }

        var source = editor.GetAutoScheduleSourceRoute(SelectedRoute);
        _sync.MarkDirty();
        QueueCommit();
        var warning = RoutePathDraftIntegrity.FormatWarning(
            RoutePathDraftIntegrity.EvaluatePackageRoute(editor.PackageRoot, SelectedRoute));
        StatusMessage = warning is null
            ? (string.IsNullOrWhiteSpace(source)
                ? "Navidaten kopiert."
                : $"Navidaten von „{source}“ nach „{SelectedRoute}“ kopiert.")
            : $"Navidaten kopiert – Warnung: {warning}";
        if (warning is not null)
        {
            SmartConfirmDialog.ShowInfo(
                Application.Current?.MainWindow,
                "Fahrweg-Prüfung",
                warning + "\n\nIm Fahrweg-Editor „Fahrweg bereinigen“ nutzen oder Vorlage neu snappen und erneut kopieren.",
                width: 560);
        }
    }

    private bool CanCopyNavigationDataForSelectedRoute()
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return false;
        }

        var editor = AppServices.Routes.Editor;
        return editor is not null &&
               !string.IsNullOrWhiteSpace(editor.GetAutoScheduleSourceRoute(SelectedRoute));
    }

    [RelayCommand(CanExecute = nameof(CanLinkRouteChange))]
    private void LinkRouteChange()
    {
        var editor = AppServices.Routes.Editor;
        if (editor is null || string.IsNullOrWhiteSpace(SelectedRoute))
        {
            StatusMessage = "Kein Route-Paket geladen bzw. keine Route ausgewählt.";
            return;
        }

        try
        {
            PrepareEditorForAutoSchedule(editor);
            var owner = Application.Current?.MainWindow;
            if (!RouteChangeLinkDialog.TryShow(owner, editor, SelectedRoute, out var error))
            {
                if (!string.IsNullOrWhiteSpace(error))
                {
                    StatusMessage = error;
                }

                return;
            }

            _sync.MarkDirty();
            _needsStopTemplateEnrich = true;
            _routeSearchHaystack.Clear();
            ApplyRouteFilter();
            ReloadStopsForSelectedRoute();
            StatusMessage = "Routenwechsel verknüpft – Name und Auftragsnummer übernommen. Bitte „Speichern“.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Routenwechsel konnte nicht verknüpft werden: {ex.Message}";
        }
    }

    private bool CanLinkRouteChange()
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute) || AppServices.Routes.Editor is null)
        {
            return false;
        }

        return RouteChangeLinkDialog.ResolveEndStop(AppServices.Routes.Editor, SelectedRoute) is not null;
    }

    [RelayCommand]
    private void ShowRouteChain()
    {
        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            StatusMessage = "Kein Route-Paket geladen.";
            return;
        }

        try
        {
            PrepareEditorForAutoSchedule(editor);
            var owner = Application.Current?.MainWindow;
            string? initialLineCourse = null;
            if (!string.IsNullOrWhiteSpace(SelectedRoute))
            {
                var parsed = RouteDisplayHelper.Parse(SelectedRoute);
                if (!string.IsNullOrWhiteSpace(parsed.LineCourse))
                {
                    initialLineCourse = parsed.LineCourse;
                }
            }

            var dialog = new RouteChainDialog(
                editor,
                initialLineCourse,
                onPackageChanged: selectRouteKey =>
                {
                    _sync.MarkDirty();
                    _needsStopTemplateEnrich = true;
                    if (!string.IsNullOrWhiteSpace(selectRouteKey))
                    {
                        // Suche so setzen, dass die neuen Fahrten in der Routenliste sichtbar sind.
                        var parsed = RouteDisplayHelper.Parse(selectRouteKey);
                        if (!string.IsNullOrWhiteSpace(parsed.LineCourse))
                        {
                            SearchQuery = parsed.LineCourse;
                        }

                        ReloadRoutesList(selectRouteKey);
                        if (SelectedRoute is null ||
                            !RouteDisplayHelper.RouteKeysMatch(SelectedRoute, selectRouteKey))
                        {
                            // Exakter Key ggf. durch Filter/Sortierung – per Tripnummer nachziehen.
                            var match = FilteredRoutes.FirstOrDefault(r =>
                                RouteDisplayHelper.RouteKeysMatch(r, selectRouteKey));
                            if (match is not null)
                            {
                                SelectedRoute = match;
                            }
                        }

                        StatusMessage =
                            $"Routenschnur kopiert – neue Fahrten sind in der Routenliste " +
                            $"(Suche: {SearchQuery}). Bitte „Speichern“.";
                    }
                    else
                    {
                        ReloadRoutesList(SelectedRoute);
                        LoadRouteOperatingDaysForSelection(SelectedRoute);
                        LoadRouteSchoolHolidayForSelection(SelectedRoute);
                        LoadRouteDateRangeForSelection(SelectedRoute);
                        LoadRouteOperatingDatesForSelection(SelectedRoute);
                    }
                })
            {
                Owner = owner
            };
            dialog.ShowDialog();
            // Nach Schließen erneut laden (Gültigkeit ändern / Kopieren während Dialog).
            ReloadRoutesList(SelectedRoute);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Routenschnur konnte nicht geöffnet werden: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ExportScheduleHtml()
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute))
        {
            StatusMessage = "Bitte zuerst eine Route auswählen.";
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            StatusMessage = "Kein Route-Paket geladen.";
            return;
        }

        var routeStops = editor.GetStops(SelectedRoute).Where(s => !s.IsWaypoint).ToList();
        if (routeStops.Count == 0)
        {
            StatusMessage = "Keine Haltestellen für Fahrplan gefunden.";
            return;
        }

        try
        {
            var html = RouteScheduleHtmlExporter.BuildHtml(SelectedRoute, routeStops);
            var fileName = RouteScheduleHtmlExporter.BuildFileName(SelectedRoute);
            var targetDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SmartOepnv",
                "Fahrplaene");
            Directory.CreateDirectory(targetDir);
            var targetPath = Path.Combine(targetDir, fileName);
            File.WriteAllText(targetPath, html, System.Text.Encoding.UTF8);

            Process.Start(new ProcessStartInfo
            {
                FileName = targetPath,
                UseShellExecute = true
            });

            // Ordner im Explorer zeigen (AppData\Local ist sonst leicht zu übersehen)
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{targetPath}\"",
                UseShellExecute = true
            });

            StatusMessage = $"Fahrplan gespeichert unter:{Environment.NewLine}{targetPath}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Fehler beim Erstellen des Fahrplans: {ex.Message}";
        }
    }

    private void LoadRouteOperatingDaysForSelection(string? routeKey)
    {
        var editor = AppServices.Routes.Editor;
        if (string.IsNullOrWhiteSpace(routeKey) || editor is null)
        {
            ApplyRouteOperatingDayToSelection([]);
            RouteOperatingDaysDisplay = string.Empty;
            return;
        }

        var configured = editor.GetRouteOperatingDays(routeKey);
        var selected = RouteOperatingDaysEditor.IsConfiguredForAllDays(configured)
            ? RouteOperatingDaysEditor.AllDays.ToHashSet()
            : configured;
        ApplyRouteOperatingDayToSelection(selected);
        RouteOperatingDaysDisplay = DutyOperatingDayHelper.FormatDisplay(selected);
    }

    private void LoadRouteSchoolHolidayForSelection(string? routeKey)
    {
        _suppressSchoolHolidaySync = true;
        try
        {
            var editor = AppServices.Routes.Editor;
            var mode = string.IsNullOrWhiteSpace(routeKey) || editor is null
                ? RouteSchoolHolidayMode.Always
                : editor.GetRouteSchoolHolidayMode(routeKey);
            RouteOnlySchoolHolidays = mode == RouteSchoolHolidayMode.OnlySchoolHolidays;
            RouteOnlyOutsideSchoolHolidays = mode == RouteSchoolHolidayMode.OnlyOutsideSchoolHolidays;
        }
        finally
        {
            _suppressSchoolHolidaySync = false;
        }
    }

    partial void OnRouteOnlySchoolHolidaysChanged(bool value)
    {
        if (_suppressSchoolHolidaySync)
        {
            return;
        }

        if (value && RouteOnlyOutsideSchoolHolidays)
        {
            _suppressSchoolHolidaySync = true;
            RouteOnlyOutsideSchoolHolidays = false;
            _suppressSchoolHolidaySync = false;
        }

        PersistRouteSchoolHolidayFromSelection();
    }

    partial void OnRouteOnlyOutsideSchoolHolidaysChanged(bool value)
    {
        if (_suppressSchoolHolidaySync)
        {
            return;
        }

        if (value && RouteOnlySchoolHolidays)
        {
            _suppressSchoolHolidaySync = true;
            RouteOnlySchoolHolidays = false;
            _suppressSchoolHolidaySync = false;
        }

        PersistRouteSchoolHolidayFromSelection();
    }

    private void PersistRouteSchoolHolidayFromSelection()
    {
        if (_suppressSchoolHolidaySync || string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return;
        }

        var mode = RouteOnlySchoolHolidays
            ? RouteSchoolHolidayMode.OnlySchoolHolidays
            : RouteOnlyOutsideSchoolHolidays
                ? RouteSchoolHolidayMode.OnlyOutsideSchoolHolidays
                : RouteSchoolHolidayMode.Always;
        var newRouteKey = editor.ApplySchoolHolidayModeChange(SelectedRoute, mode);
        MarkRoutesDirty();
        _keepRouteSettingsExpandedOnRouteChange = true;
        try
        {
            ReloadRoutesList(newRouteKey);
        }
        finally
        {
            _keepRouteSettingsExpandedOnRouteChange = false;
        }
    }

    private void LoadRouteDateRangeForSelection(string? routeKey)
    {
        var editor = AppServices.Routes.Editor;
        _suppressDateRangeSync = true;
        try
        {
            if (string.IsNullOrWhiteSpace(routeKey) || editor is null)
            {
                RouteDateFrom = string.Empty;
                RouteDateTo = string.Empty;
                RouteDateRangeDisplay = string.Empty;
                return;
            }

            var range = editor.GetRouteDateRange(routeKey);
            RouteDateFrom = range.From is { } from ? RouteDateRange.FormatDate(from) : string.Empty;
            RouteDateTo = range.To is { } to ? RouteDateRange.FormatDate(to) : string.Empty;
            RouteDateRangeDisplay = RouteDateRange.FormatDisplay(range);
        }
        finally
        {
            _suppressDateRangeSync = false;
        }
    }

    private void PersistRouteDateRangeFromSelection()
    {
        if (_suppressDateRangeSync || string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return;
        }

        if (!RouteDateRange.TryParse(RouteDateFrom, RouteDateTo, out var range))
        {
            StatusMessage = "Ungültiges Datum – bitte TT.MM.JJJJ verwenden (von ≤ bis).";
            return;
        }

        editor.SetRouteDateRange(SelectedRoute, range.IsRestricted ? range : null);
        RouteDateRangeDisplay = RouteDateRange.FormatDisplay(range);
        _sync.MarkDirty();
        StatusMessage = range.IsRestricted
            ? $"Gültigkeit für „{SelectedRoute}“ gesetzt – bitte speichern."
            : $"Gültigkeit für „{SelectedRoute}“ entfernt – bitte speichern.";
    }

    private void LoadRouteOperatingDatesForSelection(string? routeKey)
    {
        var editor = AppServices.Routes.Editor;
        _suppressOperatingDatesSync = true;
        try
        {
            if (string.IsNullOrWhiteSpace(routeKey) || editor is null)
            {
                RouteOperatingDatesText = string.Empty;
                RouteOperatingDatesDisplay = string.Empty;
                return;
            }

            var dates = editor.GetRouteOperatingDates(routeKey);
            RouteOperatingDatesText = RouteOperatingDatesEditor.FormatDisplay(dates);
            RouteOperatingDatesDisplay = RouteOperatingDatesText;
        }
        finally
        {
            _suppressOperatingDatesSync = false;
        }
    }

    private void PersistRouteOperatingDatesFromSelection()
    {
        if (_suppressOperatingDatesSync || string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return;
        }

        if (!RouteOperatingDatesEditor.TryParseDateList(
                RouteOperatingDatesText,
                out var dates,
                out var error))
        {
            StatusMessage = error ?? "Ungültige Betriebstage.";
            return;
        }

        editor.SetRouteOperatingDates(SelectedRoute, dates);
        RouteOperatingDatesDisplay = RouteOperatingDatesEditor.FormatDisplay(dates);
        _sync.MarkDirty();
        StatusMessage = dates.Count > 0
            ? $"Betriebstage für „{SelectedRoute}“ gesetzt ({dates.Count}) – bitte speichern."
            : $"Betriebstage für „{SelectedRoute}“ entfernt – bitte speichern.";
    }

    private void LoadRouteInteriorDisplayDestinationForSelection(string? routeKey)
    {
        var editor = AppServices.Routes.Editor;
        _suppressInteriorDestinationSync = true;
        try
        {
            RouteInteriorDisplayDestination = string.IsNullOrWhiteSpace(routeKey) || editor is null
                ? string.Empty
                : editor.GetRouteInteriorDisplayDestination(routeKey);
        }
        finally
        {
            _suppressInteriorDestinationSync = false;
        }
    }

    private void PersistRouteInteriorDisplayDestinationFromSelection()
    {
        if (_suppressInteriorDestinationSync || string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return;
        }

        editor.SetRouteInteriorDisplayDestination(SelectedRoute, RouteInteriorDisplayDestination);
        _sync.MarkDirty();
        StatusMessage = $"Haltestellenanzeige-Zieltext für „{SelectedRoute}“ geändert – bitte speichern.";
    }

    private void LoadRouteInteriorHintForSelection(string? routeKey)
    {
        var editor = AppServices.Routes.Editor;
        _suppressInteriorHintSync = true;
        try
        {
            RouteInteriorHint = string.IsNullOrWhiteSpace(routeKey) || editor is null
                ? string.Empty
                : editor.GetRouteInteriorHint(routeKey);
        }
        finally
        {
            _suppressInteriorHintSync = false;
        }
    }

    private void PersistRouteInteriorHintFromSelection()
    {
        if (_suppressInteriorHintSync || string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return;
        }

        editor.SetRouteInteriorHint(SelectedRoute, RouteInteriorHint);
        _sync.MarkDirty();
        StatusMessage = string.IsNullOrWhiteSpace(RouteInteriorHint)
            ? $"Hinweis für „{SelectedRoute}“ entfernt – bitte speichern."
            : $"Hinweis für „{SelectedRoute}“ geändert – bitte speichern.";
    }

    private void LoadRouteAnnouncementVoiceForSelection(string? routeKey)
    {
        var editor = AppServices.Routes.Editor;
        _suppressAnnouncementVoiceSync = true;
        try
        {
            var stored = string.IsNullOrWhiteSpace(routeKey) || editor is null
                ? string.Empty
                : editor.GetRouteAnnouncementVoice(routeKey);
            RouteAnnouncementVoice = AnnouncementVoiceFiles.LabelFor(stored);
        }
        finally
        {
            _suppressAnnouncementVoiceSync = false;
        }
    }

    private void PersistRouteAnnouncementVoiceFromSelection()
    {
        if (_suppressAnnouncementVoiceSync || string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return;
        }

        editor.SetRouteAnnouncementVoice(
            SelectedRoute,
            AnnouncementVoiceFiles.StorageValueForLabel(RouteAnnouncementVoice));
        _sync.MarkDirty();
        StatusMessage = AnnouncementVoiceFiles.IsVoice2(
                AnnouncementVoiceFiles.StorageValueForLabel(RouteAnnouncementVoice))
            ? $"Ansagestimme für „{SelectedRoute}“: Stimme 2 (_2.wav, sonst Petra) – bitte speichern."
            : $"Ansagestimme für „{SelectedRoute}“: Linguatec Petra – bitte speichern.";
    }

    private void LoadRouteItcsRouteListForSelection(string? routeKey)
    {
        var editor = AppServices.Routes.Editor;
        _suppressItcsRouteListSync = true;
        try
        {
            RouteItcsRouteListEnabled = !string.IsNullOrWhiteSpace(routeKey) && editor is not null &&
                                        editor.IsRouteInItcsRouteList(routeKey);
        }
        finally
        {
            _suppressItcsRouteListSync = false;
        }
    }

    private void PersistRouteItcsRouteListFromSelection()
    {
        if (_suppressItcsRouteListSync || string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return;
        }

        editor.SetRouteInItcsRouteList(SelectedRoute, RouteItcsRouteListEnabled);
        _sync.MarkDirty();
        StatusMessage = RouteItcsRouteListEnabled
            ? $"Route „{SelectedRoute}“ erscheint in der ITCS-Routenliste – bitte speichern."
            : $"Route „{SelectedRoute}“ nicht in der ITCS-Routenliste – bitte speichern.";
    }

    private string? TrunkDirection => string.IsNullOrWhiteSpace(SelectedRoute)
        ? null : AppServices.Routes.Editor?.Trunks.Get(SelectedRoute);

    public bool IsOutboundTrunk { get => TrunkDirection == "hin"; set => SetTrunk("hin", value); }
    public bool IsReturnTrunk { get => TrunkDirection == "rueck"; set => SetTrunk("rueck", value); }
    public bool CanUseOutbound => TrunkConflict("hin") == null;
    public bool CanUseReturn => TrunkConflict("rueck") == null;
    public string OutboundHint => TrunkConflict("hin") ?? "Vollständige Hinfahrt für GPS-Teilfahrten";
    public string ReturnHint => TrunkConflict("rueck") ?? "Vollständige Rückfahrt für GPS-Teilfahrten";

    private string? TrunkConflict(string direction)
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute) || TrunkRoutes.Line(SelectedRoute).Length == 0)
            return "Bitte zuerst eine Linie hinterlegen.";
        var owner = AppServices.Routes.Editor?.Trunks.Assigned(SelectedRoute, direction);
        return owner == null || TrunkDirection == direction ? null : $"Bereits belegt durch {owner}";
    }

    private void SetTrunk(string direction, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute) || AppServices.Routes.Editor is not { } editor ||
            (!enabled && TrunkDirection != direction)) return;
        if (editor.Trunks.Set(SelectedRoute, enabled ? direction : null))
        {
            _sync.MarkDirty();
            StatusMessage = enabled ? "Stammroute zugeordnet. Bitte speichern." : "Zuordnung entfernt. Bitte speichern.";
        }
        RefreshTrunks();
    }

    private void RefreshTrunks()
    {
        foreach (var name in new[] { nameof(IsOutboundTrunk), nameof(IsReturnTrunk), nameof(CanUseOutbound),
                     nameof(CanUseReturn), nameof(OutboundHint), nameof(ReturnHint) })
            OnPropertyChanged(name);
    }

    private void LoadRouteMainDeviceOnlyForSelection(string? routeKey)
    {
        var editor = AppServices.Routes.Editor;
        _suppressMainDeviceOnlySync = true;
        try
        {
            RouteMainDeviceOnly = !string.IsNullOrWhiteSpace(routeKey) && editor is not null &&
                                  editor.IsRouteMainDeviceOnly(routeKey);
        }
        finally
        {
            _suppressMainDeviceOnlySync = false;
        }
    }

    private void PersistRouteMainDeviceOnlyFromSelection()
    {
        if (_suppressMainDeviceOnlySync || string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return;
        }

        editor.SetRouteMainDeviceOnly(SelectedRoute, RouteMainDeviceOnly);
        _sync.MarkDirty();
        StatusMessage = RouteMainDeviceOnly
            ? $"Route „{SelectedRoute}“ nur für Hauptnutzergeräte – bitte speichern."
            : $"Route „{SelectedRoute}“ für alle Geräte sichtbar – bitte speichern.";
    }

    private void AttachRouteOperatingDayHandler(OperatingDayOptionItem item)
    {
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(OperatingDayOptionItem.IsSelected) || _suppressOperatingDaySync)
            {
                return;
            }

            PersistRouteOperatingDaysFromSelection();
        };
    }

    private void PersistRouteOperatingDaysFromSelection()
    {
        if (_suppressOperatingDaySync || string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return;
        }

        var newRouteKey = SyncSelectedRouteOperatingDaysToEditor();
        if (string.IsNullOrWhiteSpace(newRouteKey))
        {
            return;
        }

        MarkRoutesDirty();
        _keepRouteSettingsExpandedOnRouteChange = true;
        try
        {
            ReloadRoutesList(newRouteKey);
        }
        finally
        {
            _keepRouteSettingsExpandedOnRouteChange = false;
        }
    }

    private string? SyncSelectedRouteOperatingDaysToEditor()
    {
        if (string.IsNullOrWhiteSpace(SelectedRoute))
        {
            return SelectedRoute;
        }

        var editor = AppServices.Routes.Editor;
        if (editor is null)
        {
            return SelectedRoute;
        }

        var selected = RouteOperatingDaySelections
            .Where(option => option.IsSelected)
            .Select(option => option.Day)
            .ToList();
        var newRouteKey = editor.ApplyOperatingDaysChange(SelectedRoute, selected);
        RouteOperatingDaysDisplay = DutyOperatingDayHelper.FormatDisplay(selected);
        return newRouteKey;
    }

    private void ApplyRouteOperatingDayToSelection(IEnumerable<DutyOperatingDay> days)
    {
        _suppressOperatingDaySync = true;
        try
        {
            var set = days.ToHashSet();
            foreach (var option in RouteOperatingDaySelections)
            {
                option.IsSelected = set.Count == 0 || set.Contains(option.Day);
            }
        }
        finally
        {
            _suppressOperatingDaySync = false;
        }

        OnPropertyChanged(nameof(HasRouteOperatingDaysDisplay));
    }

    private void MarkRoutesDirty()
    {
        CancelSaveButtonSuccessFeedback();
        _sync.MarkDirty();
        StatusMessage = string.IsNullOrWhiteSpace(SelectedRoute)
            ? StatusMessage
            : $"Verkehrstage für „{SelectedRoute}“ geändert – bitte speichern.";
    }
}
