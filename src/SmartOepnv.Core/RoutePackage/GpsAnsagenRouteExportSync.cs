using System.Text.Json.Nodes;
using SmartOepnv.Core;
using SmartOepnv.Core.Dienstvorlagen;
using SmartOepnv.Core.RoutePath;

namespace SmartOepnv.Core.RoutePackage;

/// <summary>
/// Schreibt Route-Pakete im Format von GPSAnsagen „Route an alle Fahrzeuge senden“
/// (<see cref="RouteDistributionManager"/> / routes_export.json).
/// </summary>
public static class GpsAnsagenRouteExportSync
{
    public const string LiteExportProfile = "lite";

    /// <summary>
    /// <c>routeStops</c> als Kartei-Verweis + Overlay (siehe <see cref="GpsAnsagenStopJson.WriteCatalogOverlay"/>).
    /// </summary>
    public const string RouteStopsFormatCatalogOverlay = "catalogOverlay";

    private static readonly string[] LiteVehicleUpdateStripKeys =
    [
        "embeddedSounds",
        // specialAnnouncements kann audioData enthalten → groß; Flags kommen über managedAnnouncementTemplates
        "specialAnnouncements",
        "allowedRoutes",
        // managedAnnouncementTemplates bewusst NICHT strippen – „In Sonderansagen anzeigen“ & Kartei-Metadaten
        // managedStopTemplates bewusst NICHT strippen – nötig für Katalog-Overlays auf dem Gerät
        // employeeRoster und registeredVehicles bleiben im Update: die App ersetzt die lokale Liste,
        // sobald der Schlüssel vorhanden ist. Fehlt er, kommen neue Mitarbeiter nie auf dem Gerät an.
        "messageTemplates",
        "mailTemplates",
        "driverDutyDispatches",
        "driverDutyDispatchesMeta",
        EndStopAnnouncementResolver.RootJsonFieldName
    ];

    public static void ApplyToPackage(EditableRoutePackage package, JsonObject root, LocalWorkspaceStore? workspace = null)
    {
        ApplyToPackage(package, root, workspace, rebuildEmbeddedMedia: true);
    }

    /// <param name="rebuildEmbeddedMedia">
    /// false = embeddedSounds/Sonderansagen-Audio im Root belassen (schneller lokaler Stop-/Routen-Save).
    /// true = vollständige Neu-Einbettung (Ansagen-Kartei, Fahrzeug-Export, …).
    /// </param>
    public static void ApplyToPackage(
        EditableRoutePackage package,
        JsonObject root,
        LocalWorkspaceStore? workspace,
        bool rebuildEmbeddedMedia)
    {
        var allStops = package.StopsByRoute.Values.SelectMany(s => s).ToList();
        // Nur noch vorhandene Routen folgen – gelöschte Routenwechsel-Ziele sonst als leere Hüllen.
        var collectedRoutes = RouteDistributionRouteCollector.CollectAllRoutesForDistribution(
            package.RouteNames,
            allStops,
            package.RouteNames);

        var packageRoutes = RoutePackageRouteKeyHelper
            .DistinctCanonicalKeys(
                collectedRoutes
                    .Union(package.RouteNames)
                    .Union(package.StopsByRoute.Keys.Where(k => package.StopsByRoute[k].Count > 0))
                    .Union(RoutePackagePhoneMetadata.GetRouteKeysFromBlock(root, "routePathDrafts"))
                    .Union(RoutePackagePhoneMetadata.GetRouteKeysFromBlock(root, "routeOfflineGuidance")))
            .ToList();

        SyncRoutesAndLineCourse(
            packageRoutes,
            root,
            package.RouteInteriorDisplayDestinationsByRoute,
            package.RouteAnnouncementVoicesByRoute,
            package.RouteInteriorHintsByRoute);
        // Wie Lite-Update: routeStops als Kartei-Overlays (Audio weiterhin separat in embeddedSounds).
        ManagedStopTemplateEditor.SaveToRoot(root, package.StopTemplates);
        SyncRouteStops(package, packageRoutes, root, catalogOverlays: true);
        root.Remove("routeDirections");
        RoutePackagePhoneMetadata.SyncStringKeyedRouteBlocks(root, "routeOfflineGuidance", packageRoutes);
        RoutePathDraftRepository.NormalizeDraftKeysToCanonical(root);
        RoutePackagePhoneMetadata.SyncStringKeyedRouteBlocks(root, "routePathDrafts", packageRoutes);
        DateBasedHintsEditor.SaveToRoot(root, package.DateBasedHints);
        LineReplacementList.SaveToRoot(root, package.LineReplacements);
        RoutePackagePhoneMetadata.SaveOutsideDisplays(root, package.OutsideDisplays);
        RoutePackagePhoneMetadata.SaveAllowedRoutes(
            root,
            collectedRoutes.Select(RouteDisplayHelper.ToDistributionDisplayString),
            package.AdditionalAllowedRoutes);
        EmployeeRosterEditor.SaveToRoot(root, package.Employees);
        RegisteredVehiclesEditor.SaveToRoot(
            root,
            package.RegisteredVehicles,
            package.RegisteredVehiclePhoneRedirects);
        MessageTemplatesEditor.SaveToRoot(root, package.MessageTemplates, package.MailTemplates);
        AnnouncementSoundFileResolver.ApplyResolvedFileNames(
            package.AnnouncementTemplates,
            root,
            workspace);
        ManagedAnnouncementTemplateEditor.SaveToRoot(root, package.AnnouncementTemplates);
        SyncTicketingToRoot(package, root);
        if (rebuildEmbeddedMedia)
        {
            EnsureAnnouncementSoundsFromWorkspace(root, package, workspace);
            SyncEmbeddedSounds(package, root, workspace);
            SyncEndStopAnnouncementMetadata(package, root, workspace);
            SyncStartStopGreetingMetadata(package, root, workspace);
            SpecialAnnouncementsEditor.SyncToRootFromTemplates(root, package.AnnouncementTemplates, workspace);
        }

        RouteOperatingDaysEditor.SaveToRoot(root, ScheduleRouteKeys(package, packageRoutes), package.RouteOperatingDaysByRoute);
        RouteDateRangeEditor.SaveToRoot(root, packageRoutes, package.RouteDateRangesByRoute);
        RouteOperatingDatesEditor.SaveToRoot(root, packageRoutes, package.RouteOperatingDatesByRoute);
        RouteSchoolHolidayEditor.SaveToRoot(root, ScheduleRouteKeys(package, packageRoutes), package.RouteSchoolHolidayByRoute);
        WriteSchoolHolidays(root, package);
        RouteInteriorDisplayDestinationEditor.SaveToRoot(
            root,
            packageRoutes,
            package.RouteInteriorDisplayDestinationsByRoute);
        RouteInteriorHintEditor.SaveToRoot(root, packageRoutes, package.RouteInteriorHintsByRoute);
        RouteAnnouncementVoiceEditor.SaveToRoot(
            root,
            packageRoutes,
            package.RouteAnnouncementVoicesByRoute);
        RouteChainIdentityEditor.SaveToRoot(root, packageRoutes, package.RouteChainIdentitiesByRoute);
        RouteItcsRouteListEditor.SaveToRoot(root, packageRoutes, package.RoutesExcludedFromItcsRouteList);
        RouteMainDeviceOnlyEditor.SaveToRoot(root, packageRoutes, package.RoutesMainDeviceOnly);
        package.Trunks.Save(root, packageRoutes);
        AutoScheduleSourceRouteEditor.SaveToRoot(root, packageRoutes, package.AutoScheduleSourceByRoute);
        ExpandScheduleVariantsForVehicle(root, package);
    }

    private static IEnumerable<string> ScheduleRouteKeys(EditableRoutePackage package, IEnumerable<string> packageRoutes) =>
        package.RouteNames.Concat(packageRoutes);

    private static void WriteSchoolHolidays(JsonObject root, EditableRoutePackage package)
    {
        var stored = NrwSchoolHolidayStore.Load();
        if (stored.Periods.Count > 0)
        {
            NrwSchoolHolidayStore.WriteToRoot(root, stored);
            return;
        }

        if (package.NrwSchoolHolidays.Count == 0)
        {
            return;
        }

        NrwSchoolHolidayStore.WriteToRoot(
            root,
            new NrwSchoolHolidaySnapshot { Periods = package.NrwSchoolHolidays.ToList() });
    }

    private static void SyncEndStopAnnouncementMetadata(
        EditableRoutePackage package,
        JsonObject root,
        LocalWorkspaceStore? workspace)
    {
        var stops = package.StopsByRoute.Values.SelectMany(s => s).ToList();
        var needsEn = stops.Any(s => s.PlayEndStopAnnouncementEn);
        var needsNl = stops.Any(s => s.PlayEndStopAnnouncementNl);

        if (!needsEn)
        {
            root.Remove(EndStopAnnouncementResolver.RootJsonFieldName);
        }
        else
        {
            var fileName = EndStopAnnouncementResolver.TryResolveEmbeddedFileName(
                package.AnnouncementTemplates,
                root,
                workspace,
                EndStopAnnouncementResolver.Language.English);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                root.Remove(EndStopAnnouncementResolver.RootJsonFieldName);
            }
            else
            {
                root[EndStopAnnouncementResolver.RootJsonFieldName] = fileName;
            }
        }

        if (!needsNl)
        {
            root.Remove(EndStopAnnouncementResolver.RootJsonFieldNameNl);
        }
        else
        {
            var fileNameNl = EndStopAnnouncementResolver.TryResolveEmbeddedFileName(
                package.AnnouncementTemplates,
                root,
                workspace,
                EndStopAnnouncementResolver.Language.Dutch);
            if (string.IsNullOrWhiteSpace(fileNameNl))
            {
                root.Remove(EndStopAnnouncementResolver.RootJsonFieldNameNl);
            }
            else
            {
                root[EndStopAnnouncementResolver.RootJsonFieldNameNl] = fileNameNl;
            }
        }
    }

    private static void SyncStartStopGreetingMetadata(
        EditableRoutePackage package,
        JsonObject root,
        LocalWorkspaceStore? workspace)
    {
        var needsGreeting = package.StopsByRoute.Values
            .SelectMany(stops => stops)
            .Any(s => s.PlayStartStopGreeting);

        if (!needsGreeting)
        {
            root.Remove(StartStopGreetingResolver.Part1RootJsonFieldName);
            root.Remove(StartStopGreetingResolver.Part1SequenceRootJsonFieldName);
            root.Remove(StartStopGreetingResolver.Part2RootJsonFieldName);
            root.Remove(StartStopGreetingResolver.SondergongRootJsonFieldName);
            return;
        }

        if (StartStopGreetingResolver.Part1UsesSequencePlayback(package.AnnouncementTemplates))
        {
            var sequence = StartStopGreetingResolver.TryGetPart1Sequence(package.AnnouncementTemplates);
            root[StartStopGreetingResolver.Part1SequenceRootJsonFieldName] =
                AnnouncementSequenceExport.WriteSequenceJson(sequence);
            root.Remove(StartStopGreetingResolver.Part1RootJsonFieldName);
        }
        else
        {
            root.Remove(StartStopGreetingResolver.Part1SequenceRootJsonFieldName);
            var part1 = StartStopGreetingResolver.TryResolvePart1FileName(
                package.AnnouncementTemplates,
                root,
                workspace);
            if (string.IsNullOrWhiteSpace(part1))
            {
                root.Remove(StartStopGreetingResolver.Part1RootJsonFieldName);
            }
            else
            {
                root[StartStopGreetingResolver.Part1RootJsonFieldName] = part1;
            }
        }

        var part2 = StartStopGreetingResolver.TryResolvePart2FileName(
            package.AnnouncementTemplates,
            root,
            workspace);
        if (string.IsNullOrWhiteSpace(part2))
        {
            root.Remove(StartStopGreetingResolver.Part2RootJsonFieldName);
        }
        else
        {
            root[StartStopGreetingResolver.Part2RootJsonFieldName] = part2;
        }

        var sondergong = StartStopGreetingResolver.TryResolveSondergongFileName(
            AppServices.IsInitialized ? AppServices.PlanerAppSettings?.Load() : null);
        if (string.IsNullOrWhiteSpace(sondergong))
        {
            root.Remove(StartStopGreetingResolver.SondergongRootJsonFieldName);
        }
        else
        {
            root[StartStopGreetingResolver.SondergongRootJsonFieldName] = sondergong.Trim();
        }
    }

    /// <summary>
    /// Legt fehlende Ansagen-Töne aus dem Workspace in <c>embeddedSounds</c> ab (Sonderansagen inkl.).
    /// Fehlt die referenzierte Datei, wird der Ton der verknüpften Haltestellen-Vorlage verwendet
    /// (z. B. Ansage 0162 → Stop-Vorlage 00138 mit 0081_…_zusammen.wav).
    /// </summary>
    private static void EnsureAnnouncementSoundsFromWorkspace(
        JsonObject root,
        EditableRoutePackage package,
        LocalWorkspaceStore? workspace)
    {
        if (workspace is null)
        {
            return;
        }

        var existing = GpsAnsagenEmbeddedSoundsJson.ReadAllEntries(root);
        foreach (var template in package.AnnouncementTemplates)
        {
            var name = AnnouncementSoundFileResolver.TryResolve(template, root, workspace)?.Trim();
            if (!string.IsNullOrWhiteSpace(name) &&
                string.IsNullOrWhiteSpace(template.EmbeddedSoundFileName))
            {
                template.EmbeddedSoundFileName = name;
            }

            // Expliziter Dateiname existiert nicht → Ton der verknüpften Haltestellen-Vorlage
            if (!string.IsNullOrWhiteSpace(name) &&
                !existing.ContainsKey(name) &&
                PlanerEmbeddedSoundsWorkspace.TryGetLocalFilePath(workspace, name) is null &&
                (string.IsNullOrWhiteSpace(template.LocalAudioPath) || !File.Exists(template.LocalAudioPath)))
            {
                var fallback = TryResolveSoundFromLinkedStopTemplate(package, template);
                if (!string.IsNullOrWhiteSpace(fallback) &&
                    !string.Equals(fallback, name, StringComparison.OrdinalIgnoreCase))
                {
                    template.EmbeddedSoundFileName = fallback;
                    name = fallback;
                }
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (existing.ContainsKey(name))
            {
                var present = new HashSet<string>(existing.Keys, StringComparer.OrdinalIgnoreCase);
                if (AnnouncementVoiceFiles.TryEmbedVoice2Sibling(root, workspace, name, present))
                {
                    existing = GpsAnsagenEmbeddedSoundsJson.ReadAllEntries(root);
                }

                continue;
            }

            var path = PlanerEmbeddedSoundsWorkspace.TryGetLocalFilePath(workspace, name);
            if (path is null && !string.IsNullOrWhiteSpace(template.LocalAudioPath) && File.Exists(template.LocalAudioPath))
            {
                path = template.LocalAudioPath;
            }

            if (path is null)
            {
                continue;
            }

            try
            {
                EmbeddedSoundsEditor.UpsertFromFile(root, name, path);
                var names = new HashSet<string>(existing.Keys, StringComparer.OrdinalIgnoreCase) { name };
                AnnouncementVoiceFiles.TryEmbedVoice2Sibling(root, workspace, name, names);
                existing = GpsAnsagenEmbeddedSoundsJson.ReadAllEntries(root);
            }
            catch
            {
                // Einzelne Datei überspringen
            }
        }
    }

    private static string? TryResolveSoundFromLinkedStopTemplate(
        EditableRoutePackage package,
        ManagedAnnouncementTemplateItem announcement)
    {
        var stopId = announcement.StopTemplateId?.Trim() ?? string.Empty;
        if (stopId.Length == 0)
        {
            return null;
        }

        var stop = package.StopTemplates.FirstOrDefault(t =>
            string.Equals(t.Id?.Trim(), stopId, StringComparison.OrdinalIgnoreCase));
        var fileName = stop?.EmbeddedSoundFileName?.Trim();
        return string.IsNullOrWhiteSpace(fileName) ? null : fileName;
    }

    private static void SyncRoutesAndLineCourse(
        IEnumerable<string> routesToExport,
        JsonObject root,
        IDictionary<string, string> interiorDisplayDestinations,
        IDictionary<string, string> announcementVoices,
        IDictionary<string, string> interiorHints)
    {
        var simpleRoutes = new JsonArray();
        var lineCourseRoutes = new JsonObject();

        foreach (var routeName in routesToExport.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            var parsed = RouteDisplayHelper.Parse(routeName);
            if (string.IsNullOrWhiteSpace(parsed.LineCourse) && string.IsNullOrWhiteSpace(parsed.TripNumber))
            {
                simpleRoutes.AddString(routeName);
                continue;
            }

            var lineCourse = RouteDisplayHelper.NormalizeLineCourse(parsed.LineCourse);
            var tripNumber = RouteDisplayHelper.NormalizeTripNumber(parsed.TripNumber);
            var pureName = parsed.Name.Trim();
            var passengerLine = (parsed.PassengerDisplayLine ?? string.Empty).Trim();

            if (lineCourseRoutes[lineCourse] is not JsonArray arr)
            {
                arr = new JsonArray();
                lineCourseRoutes[lineCourse] = arr;
            }

            var routeObj = new JsonObject
            {
                ["name"] = pureName,
                ["lineCourse"] = lineCourse,
                ["tripNumber"] = tripNumber
            };
            if (!string.IsNullOrEmpty(passengerLine))
            {
                routeObj["passengerDisplayLine"] = passengerLine;
            }

            var displayKey = RouteDisplayHelper.ToDisplayString(
                new RouteDefinition(pureName, lineCourse, tripNumber, passengerLine));
            if (!string.IsNullOrWhiteSpace(displayKey))
            {
                var interiorDestination = RouteInteriorDisplayDestinationEditor.GetForRoute(
                    interiorDisplayDestinations,
                    displayKey);
                if (!string.IsNullOrEmpty(interiorDestination))
                {
                    routeObj["interiorDestinationText"] = interiorDestination;
                }

                var interiorHint = RouteInteriorHintEditor.GetForRoute(interiorHints, displayKey);
                if (!string.IsNullOrEmpty(interiorHint))
                {
                    routeObj["interiorHint"] = interiorHint;
                }

                var announcementVoice = RouteAnnouncementVoiceEditor.GetForRoute(
                    announcementVoices,
                    displayKey);
                if (AnnouncementVoiceFiles.IsVoice2(announcementVoice))
                {
                    routeObj["announcementVoice"] = AnnouncementVoiceFiles.Voice2;
                }
            }

            arr.Add(routeObj);
        }

        root["routes"] = simpleRoutes;
        if (lineCourseRoutes.Count > 0)
        {
            root["lineCourseRoutes"] = lineCourseRoutes;
        }
        else
        {
            root.Remove("lineCourseRoutes");
        }
    }

    private static void SyncRouteStops(
        EditableRoutePackage package,
        IEnumerable<string> routesToExport,
        JsonObject root,
        bool replaceAll = true,
        bool catalogOverlays = false)
    {
        var routeStopsObject = replaceAll
            ? new JsonObject()
            : root["routeStops"] as JsonObject ?? new JsonObject();

        Dictionary<string, ManagedStopTemplateItem>? templatesByCode = null;
        if (catalogOverlays)
        {
            templatesByCode = new Dictionary<string, ManagedStopTemplateItem>(StringComparer.Ordinal);
            foreach (var template in package.StopTemplates)
            {
                var code = PlannerStopCode.Normalize(template.StopCode);
                if (!string.IsNullOrEmpty(code) && !templatesByCode.ContainsKey(code))
                {
                    templatesByCode[code] = template;
                }
            }
        }

        foreach (var canonical in routesToExport
                     .Select(RouteDisplayHelper.ToCanonicalRouteKey)
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            var distributionKey = RouteDisplayHelper.ToDistributionDisplayString(canonical);
            var exportedStops = ResolveStopsForExport(package, canonical).ToList();
            if (exportedStops.Count == 0)
            {
                // Leere Liste nicht mitschicken: das Gerät würde die Fahrt sonst ohne Haltestellen installieren.
                continue;
            }

            if (!replaceAll)
            {
                routeStopsObject.Remove(distributionKey);
            }

            var stopsArray = new JsonArray();
            foreach (var stop in exportedStops)
            {
                if (catalogOverlays && templatesByCode != null)
                {
                    var code = PlannerStopCode.Normalize(stop.PlannerStopCode);
                    templatesByCode.TryGetValue(code, out var catalog);
                    stopsArray.Add(GpsAnsagenStopJson.WriteCatalogOverlay(stop, distributionKey, catalog));
                }
                else
                {
                    stopsArray.Add(GpsAnsagenStopJson.Write(stop, distributionKey));
                }
            }

            routeStopsObject[distributionKey] = stopsArray;
        }

        root["routeStops"] = routeStopsObject;
        if (catalogOverlays)
        {
            root["routeStopsFormat"] = RouteStopsFormatCatalogOverlay;
        }
        else
        {
            root.Remove("routeStopsFormat");
        }
    }

    private static IEnumerable<RouteStopItem> ResolveStopsForExport(EditableRoutePackage package, string canonical)
    {
        // Der Verteilungsschlüssel ohne Verkehrstage kann noch eine ältere Kopie enthalten.
        // Bei genau einer aktiven Variante ausschließlich deren aktuellen Verlauf exportieren.
        var matches = package.RouteNames.Where(key => RouteDisplayHelper.RouteKeysMatch(key, canonical))
            .Take(2).ToList();
        if (matches.Count == 1)
        {
            return package.GetStops(matches[0]);
        }

        var stops = package.GetStops(canonical);
        if (stops.Count > 0)
        {
            return stops;
        }

        var storageKey = RoutePackageRouteKeyHelper.ResolveRouteKeyWithStops(canonical, package.StopsByRoute);
        if (!string.IsNullOrEmpty(storageKey) &&
            package.StopsByRoute.TryGetValue(storageKey, out var bucket) &&
            bucket.Count > 0)
        {
            return bucket;
        }

        return stops;
    }

    private static void SyncEmbeddedSounds(
        EditableRoutePackage package,
        JsonObject root,
        LocalWorkspaceStore? workspace)
    {
        var names = EmbeddedSoundReferences.CollectFromPackage(package, root, workspace).ToList();
        GpsAnsagenEmbeddedSoundsJson.SyncToRoot(root, names, workspace);
    }

    /// <summary>
    /// Teilpaket für Fahrzeuge: nur ausgewählte Routen (inkl. Routenwechsel-Ziele).
    /// <paramref name="pruneOthersOnDevice"/> = true setzt <c>allowedRoutes</c> (Senden), false entfernt die Allowlist (Update).
    /// </summary>
    public static string BuildVehicleTransferJson(
        EditableRoutePackage package,
        IReadOnlyList<string> selectedRouteNames,
        bool pruneOthersOnDevice,
        LocalWorkspaceStore? workspace,
        bool liteVehicleUpdate = false)
    {
        if (selectedRouteNames.Count == 0)
        {
            throw new InvalidOperationException("Mindestens eine Route auswählen.");
        }

        var allStops = package.StopsByRoute.Values.SelectMany(s => s).ToList();
        var routesToExport = RouteDistributionRouteCollector.CollectAllRoutesForDistribution(
            selectedRouteNames,
            allStops,
            package.RouteNames);

        var root = JsonNode.Parse(package.ToJson()) as JsonObject
            ?? throw new InvalidOperationException("Route-Paket konnte nicht gelesen werden.");

        // Immer Kartei + Overlays; Voll-Transfer behält Audio, Lite strippt es danach.
        ManagedStopTemplateEditor.SaveToRoot(root, package.StopTemplates);
        ApplyRouteSubsetToRoot(
            package,
            root,
            routesToExport,
            workspace,
            pruneOthersOnDevice,
            includeEmbeddedSounds: !liteVehicleUpdate,
            catalogOverlays: true);

        if (pruneOthersOnDevice)
        {
            RoutePackagePhoneMetadata.SaveAllowedRoutes(
                root,
                routesToExport.Select(RouteDisplayHelper.ToDistributionDisplayString),
                package.AdditionalAllowedRoutes);
        }
        else
        {
            root.Remove("allowedRoutes");
        }

        // Ticketing immer mitschicken (routes_export und routes_update).
        SyncTicketingToRoot(package, root);

        if (liteVehicleUpdate)
        {
            SyncLiteVehiclePhoneMetadata(package, root);
            WriteSentRosterAndVehicles(package, root);
            // Senden (prune): Katalog ersetzen. Update (Merge): Geschwisterfahrten behalten.
            ApplyLiteVehicleUpdateMetadata(root, replaceLineCourseRoutes: pruneOthersOnDevice);
        }

        root["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        root["autoImport"] = true;
        return root.ToJsonString();
    }

    /// <summary>
    /// Vollständiges Routenpaket ohne Audio – für <see cref="DropboxConstants.RouteUpdateFileName"/>.
    /// Ansagen-Kartei inkl. Sonderansagen-Flags wird mitgeschickt; Tondateien bleiben auf dem Gerät.
    /// </summary>
    public static string BuildFullLiteVehicleUpdateJson(
        EditableRoutePackage package,
        LocalWorkspaceStore? workspace)
    {
        var root = JsonNode.Parse(package.ToJson()) as JsonObject
            ?? throw new InvalidOperationException("Route-Paket konnte nicht gelesen werden.");

        ApplyLiteRouteDataToRoot(package, root, workspace);
        ApplyLiteVehicleUpdateMetadata(root, replaceLineCourseRoutes: true);
        root["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        root["autoImport"] = true;
        return root.ToJsonString();
    }

    private static void ApplyLiteRouteDataToRoot(
        EditableRoutePackage package,
        JsonObject root,
        LocalWorkspaceStore? workspace)
    {
        var allStops = package.StopsByRoute.Values.SelectMany(s => s).ToList();
        var packageRoutes = RoutePackageRouteKeyHelper
            .DistinctCanonicalKeys(
                package.RouteNames
                    .Union(package.StopsByRoute.Keys.Where(k => package.StopsByRoute[k].Count > 0))
                    .Union(RoutePackagePhoneMetadata.GetRouteKeysFromBlock(root, "routePathDrafts"))
                    .Union(RoutePackagePhoneMetadata.GetRouteKeysFromBlock(root, "routeOfflineGuidance")))
            .ToList();

        SyncRoutesAndLineCourse(
            packageRoutes,
            root,
            package.RouteInteriorDisplayDestinationsByRoute,
            package.RouteAnnouncementVoicesByRoute,
            package.RouteInteriorHintsByRoute);
        // Lite-Update: Kartei + schlanke Overlays statt voller Stop-Kopien
        ManagedStopTemplateEditor.SaveToRoot(root, package.StopTemplates);
        SyncRouteStops(package, packageRoutes, root, catalogOverlays: true);
        root.Remove("routeDirections");
        RoutePackagePhoneMetadata.SyncStringKeyedRouteBlocks(root, "routeOfflineGuidance", packageRoutes);
        RoutePathDraftRepository.NormalizeDraftKeysToCanonical(root);
        RoutePackagePhoneMetadata.SyncStringKeyedRouteBlocks(root, "routePathDrafts", packageRoutes);
        RouteOperatingDaysEditor.SaveToRoot(root, ScheduleRouteKeys(package, packageRoutes), package.RouteOperatingDaysByRoute);
        RouteDateRangeEditor.SaveToRoot(root, packageRoutes, package.RouteDateRangesByRoute);
        RouteOperatingDatesEditor.SaveToRoot(root, packageRoutes, package.RouteOperatingDatesByRoute);
        RouteSchoolHolidayEditor.SaveToRoot(root, ScheduleRouteKeys(package, packageRoutes), package.RouteSchoolHolidayByRoute);
        WriteSchoolHolidays(root, package);
        RouteInteriorDisplayDestinationEditor.SaveToRoot(
            root,
            packageRoutes,
            package.RouteInteriorDisplayDestinationsByRoute);
        RouteInteriorHintEditor.SaveToRoot(root, packageRoutes, package.RouteInteriorHintsByRoute);
        RouteAnnouncementVoiceEditor.SaveToRoot(
            root,
            packageRoutes,
            package.RouteAnnouncementVoicesByRoute);
        EnsureAnnouncementVoiceMap(root);
        RouteChainIdentityEditor.SaveToRoot(root, packageRoutes, package.RouteChainIdentitiesByRoute);
        RouteItcsRouteListEditor.SaveToRoot(root, packageRoutes, package.RoutesExcludedFromItcsRouteList);
        RouteMainDeviceOnlyEditor.SaveToRoot(root, packageRoutes, package.RoutesMainDeviceOnly);
        package.Trunks.Save(root, packageRoutes);
        AutoScheduleSourceRouteEditor.SaveToRoot(root, packageRoutes, package.AutoScheduleSourceByRoute);
        SyncLiteVehiclePhoneMetadata(package, root);
        SyncTicketingToRoot(package, root);
        WriteSentRosterAndVehicles(package, root);
        // Ansagen-Kartei + „In Sonderansagen anzeigen“ – ohne embeddedSounds / specialAnnouncements-Audio
        AnnouncementSoundFileResolver.ApplyResolvedFileNames(
            package.AnnouncementTemplates,
            root,
            workspace);
        ManagedAnnouncementTemplateEditor.SaveToRoot(root, package.AnnouncementTemplates);
        SyncStartStopGreetingMetadata(package, root, workspace);
        SyncEndStopAnnouncementMetadata(package, root, workspace);
        ExpandScheduleVariantsForVehicle(root, package);
    }

    private static void SyncLiteVehiclePhoneMetadata(EditableRoutePackage package, JsonObject root)
    {
        DateBasedHintsEditor.SaveToRoot(root, package.DateBasedHints);
        LineReplacementList.SaveToRoot(root, package.LineReplacements);
        RoutePackagePhoneMetadata.SaveOutsideDisplays(root, package.OutsideDisplays);
    }

    /// <summary>
    /// Mitarbeiter und Fahrzeuge aus dem Planer in die Datei schreiben.
    /// Die geschickte Liste ist der Stand. Ein leeres Array wird danach weggelassen,
    /// damit das Gerät die vorhandene Liste nicht löscht.
    /// </summary>
    private static void WriteSentRosterAndVehicles(EditableRoutePackage package, JsonObject root)
    {
        EmployeeRosterEditor.SaveToRoot(root, package.Employees);
        RegisteredVehiclesEditor.SaveToRoot(
            root,
            package.RegisteredVehicles,
            package.RegisteredVehiclePhoneRedirects);
    }

    /// <summary>
    /// Museums-Ticketing: Sortiment/Preise + Druckvorlage – auch im Lite-Update (ohne Audio),
    /// damit VERKAUF per routes_update.json aktualisiert werden kann.
    /// </summary>
    private static void SyncTicketingToRoot(EditableRoutePackage package, JsonObject root)
    {
        TicketProductEditor.SaveToRoot(root, package.TicketProducts);
        TicketTemplateEditor.SaveToRoot(root, package.TicketTemplate);
    }

    /// <summary>
    /// Leeres Objekt bleibt stehen. Die App erkennt daran, dass das Update die Stimme trägt
    /// und eine Fahrt ohne Eintrag auf Petra zurücksetzt. Ein fehlender Schlüssel würde die
    /// vom vollen Export gesetzte Stimme stehen lassen.
    /// </summary>
    private static void EnsureAnnouncementVoiceMap(JsonObject root)
    {
        if (root[RouteAnnouncementVoiceEditor.RootFieldName] is null)
        {
            root[RouteAnnouncementVoiceEditor.RootFieldName] = new JsonObject();
        }
    }

    private static void ApplyLiteVehicleUpdateMetadata(
        JsonObject root,
        bool replaceLineCourseRoutes)
    {
        StripLiteVehicleUpdateFields(root);
        OmitEmptyRosterSoDeviceKeepsExisting(root);
        root["exportProfile"] = LiteExportProfile;
        root["skipEmbeddedSounds"] = true;
        // true: vollständiger Lite-Katalog oder Senden (Allowlist) – App ersetzt lineCourseRoutes.
        // false: Teil-Update – mergen, sonst verschwinden Geschwisterfahrten derselben Linie/Kurs.
        root["replaceLineCourseRoutes"] = replaceLineCourseRoutes;
    }

    private static void StripLiteVehicleUpdateFields(JsonObject root)
    {
        foreach (var key in LiteVehicleUpdateStripKeys)
        {
            root.Remove(key);
        }
    }

    /// <summary>
    /// Leeres Array würde auf dem Gerät die vorhandene Liste löschen.
    /// Dann den Schlüssel weglassen, die App behält den lokalen Stand.
    /// </summary>
    private static void OmitEmptyRosterSoDeviceKeepsExisting(JsonObject root)
    {
        if (root["employeeRoster"] is JsonArray employees && employees.Count == 0)
        {
            root.Remove("employeeRoster");
            root.Remove("employeeRosterMeta");
        }

        if (root["registeredVehicles"] is JsonArray vehicles && vehicles.Count == 0)
        {
            root.Remove("registeredVehicles");
            root.Remove("registeredVehiclesMeta");
            root.Remove("registeredVehiclesPlannerMeta");
        }
    }

    private static void ApplyRouteSubsetToRoot(
        EditableRoutePackage package,
        JsonObject root,
        HashSet<string> routesToExport,
        LocalWorkspaceStore? workspace,
        bool pruneOthersOnDevice,
        bool includeEmbeddedSounds = true,
        bool catalogOverlays = false)
    {
        if (pruneOthersOnDevice)
        {
            SyncRoutesAndLineCourse(
                routesToExport,
                root,
                package.RouteInteriorDisplayDestinationsByRoute,
                package.RouteAnnouncementVoicesByRoute,
                package.RouteInteriorHintsByRoute);
            RouteAnnouncementVoiceEditor.SaveToRoot(
                root,
                routesToExport,
                package.RouteAnnouncementVoicesByRoute);
            EnsureAnnouncementVoiceMap(root);
            SyncRouteStops(package, routesToExport, root, replaceAll: true, catalogOverlays: catalogOverlays);
            RoutePackagePhoneMetadata.SyncStringKeyedRouteBlocks(root, "routeOfflineGuidance", routesToExport);
            RoutePathDraftRepository.NormalizeDraftKeysToCanonical(root);
            RoutePackagePhoneMetadata.SyncStringKeyedRouteBlocks(root, "routePathDrafts", routesToExport);
        }
        else
        {
            SyncRouteStops(package, routesToExport, root, replaceAll: false, catalogOverlays: catalogOverlays);
            SyncRoutesAndLineCourse(
                routesToExport,
                root,
                package.RouteInteriorDisplayDestinationsByRoute,
                package.RouteAnnouncementVoicesByRoute,
                package.RouteInteriorHintsByRoute);
            RouteAnnouncementVoiceEditor.SaveToRoot(
                root,
                routesToExport,
                package.RouteAnnouncementVoicesByRoute);
            EnsureAnnouncementVoiceMap(root);
        }

        root.Remove("routeDirections");
        if (includeEmbeddedSounds)
        {
            SyncEmbeddedSoundsForRoutes(package, root, routesToExport, workspace);
        }

        ExpandScheduleVariantsForVehicle(root, package);
    }

    /// <summary>
    /// Ferien- und Tagesvarianten derselben Fahrt bleiben auf dem Fahrzeug getrennte Routen.
    /// Ohne diese Aufteilung würde der kanonische Export beide Pläne zu einer Fahrt zusammenlegen.
    /// </summary>
    private static void ExpandScheduleVariantsForVehicle(JsonObject root, EditableRoutePackage package)
    {
        if (root["lineCourseRoutes"] is not JsonObject lineCourseRoutes)
        {
            return;
        }

        var groups = package.RouteNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .GroupBy(RouteDisplayHelper.ToCanonicalRouteKey, StringComparer.OrdinalIgnoreCase);

        var stops = root["routeStops"] as JsonObject;
        foreach (var group in groups)
        {
            var variants = group
                .Distinct(StringComparer.Ordinal)
                .Where(name =>
                    RouteDisplayHelper.HasScheduleVariantSuffix(name) ||
                    package.GetRouteSchoolHolidayMode(name) != RouteSchoolHolidayMode.Always)
                .ToList();
            if (variants.Count == 0)
            {
                continue;
            }

            var sample = RouteDisplayHelper.Parse(group.Key);
            var lineCourse = RouteDisplayHelper.NormalizeLineCourse(sample.LineCourse);
            if (string.IsNullOrEmpty(lineCourse) || lineCourseRoutes[lineCourse] is not JsonArray routes)
            {
                continue;
            }

            for (var i = routes.Count - 1; i >= 0; i--)
            {
                if (routes[i] is not JsonObject routeObj)
                {
                    continue;
                }

                var existing = RouteDisplayHelper.ToCanonicalRouteKey(
                    RouteDisplayHelper.ToDisplayString(new RouteDefinition(
                        routeObj["name"]?.GetValue<string>() ?? string.Empty,
                        routeObj["lineCourse"]?.GetValue<string>() ?? string.Empty,
                        routeObj["tripNumber"]?.GetValue<string>() ?? string.Empty,
                        routeObj["passengerDisplayLine"]?.GetValue<string>() ?? string.Empty)));
                if (string.Equals(existing, group.Key, StringComparison.OrdinalIgnoreCase))
                {
                    routes.RemoveAt(i);
                }
            }

            foreach (var variant in variants.OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
            {
                var parsed = RouteDisplayHelper.Parse(variant);
                var routeObj = new JsonObject
                {
                    ["name"] = parsed.Name.Trim(),
                    ["lineCourse"] = RouteDisplayHelper.NormalizeLineCourse(parsed.LineCourse),
                    ["tripNumber"] = RouteDisplayHelper.NormalizeTripNumber(parsed.TripNumber)
                };
                var passenger = (parsed.PassengerDisplayLine ?? string.Empty).Trim();
                if (passenger.Length > 0)
                {
                    routeObj["passengerDisplayLine"] = passenger;
                }

                var days = package.GetRouteOperatingDays(variant);
                if (!RouteOperatingDaysEditor.IsConfiguredForAllDays(days))
                {
                    routeObj["operatingDaysLabel"] = DutyOperatingDayHelper.FormatDisplay(days);
                }

                var holidayLabel = RouteSchoolHolidayModeText.DisplayLabel(package.GetRouteSchoolHolidayMode(variant));
                if (holidayLabel.Length > 0)
                {
                    routeObj["schoolHolidayLabel"] = holidayLabel;
                }

                routes.Add(routeObj);

                if (stops is null)
                {
                    continue;
                }

                var variantStops = package.GetStops(variant);
                if (variantStops.Count == 0)
                {
                    continue;
                }

                var displayKey = RouteDisplayHelper.ToDisplayStringWithOperatingDays(
                    parsed,
                    days,
                    package.GetRouteSchoolHolidayMode(variant));
                var stopsArray = new JsonArray();
                foreach (var stop in variantStops)
                {
                    stopsArray.Add(GpsAnsagenStopJson.Write(stop, displayKey));
                }

                stops[displayKey] = stopsArray;
            }
        }
    }

    private static void SyncEmbeddedSoundsForRoutes(
        EditableRoutePackage package,
        JsonObject root,
        HashSet<string> routesToExport,
        LocalWorkspaceStore? workspace)
    {
        var allowedCanonical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var route in routesToExport)
        {
            if (!string.IsNullOrWhiteSpace(route))
            {
                allowedCanonical.Add(RouteDisplayHelper.ToCanonicalRouteKey(route));
            }
        }

        var exportedStops = package.StopsByRoute
            .Where(kv => allowedCanonical.Contains(RouteDisplayHelper.ToCanonicalRouteKey(kv.Key)))
            .SelectMany(kv => kv.Value)
            .ToList();

        var names = EmbeddedSoundReferences
            .CollectFromPackage(package, root, workspace, exportedStops)
            .ToList();

        GpsAnsagenEmbeddedSoundsJson.SyncToRoot(root, names, workspace);
    }
}
