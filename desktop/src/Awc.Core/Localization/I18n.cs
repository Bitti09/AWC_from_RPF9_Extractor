namespace Awc.Core.Localization;

/// <summary>
/// Runtime English / German localization service matching <c>extractor/awc_i18n.py</c> and <c>radio/awc_radio.py</c>.
/// </summary>
public static class I18n
{
    private static string _language = "en";
    public static event EventHandler? LanguageChanged;

    public static string CurrentLanguage
    {
        get => _language;
        set
        {
            string normalized = value.Equals("de", StringComparison.OrdinalIgnoreCase) ? "de" : "en";
            if (_language == normalized)
            {
                return;
            }

            _language = normalized;
            LanguageChanged?.Invoke(null, EventArgs.Empty);
        }
    }

    public static IReadOnlyList<(string Code, string DisplayName)> SupportedLanguages { get; } =
    [
        ("en", "English"),
        ("de", "Deutsch"),
    ];

    private static readonly Lock RegistrySync = new();

    public static void Register(
        string gameId,
        IReadOnlyDictionary<string, string> enEntries,
        IReadOnlyDictionary<string, string>? deEntries = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentNullException.ThrowIfNull(enEntries);
        lock (RegistrySync)
        {
            foreach (var (k, v) in enEntries)
            {
                En[k] = v;
            }

            if (deEntries is not null)
            {
                foreach (var (k, v) in deEntries)
                {
                    De[k] = v;
                }
            }
        }

        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string Tr(string key)
    {
        lock (RegistrySync)
        {
            if (_language == "de" && De.TryGetValue(key, out string? de))
            {
                return de;
            }

            return En.TryGetValue(key, out string? en) ? en : key;
        }
    }

    public static string Tr(string key, params object[] args)
    {
        string fmt = Tr(key);
        try
        {
            return string.Format(fmt, args);
        }
        catch
        {
            return fmt;
        }
    }

    private static readonly Dictionary<string, string> En = new(StringComparer.Ordinal)
    {
        // Shared
        ["app_tool_title"] = "Game Audio Tool",
        ["app_radio_title"] = "Game Audio Radio",
        ["lbl_game"] = "Game:",
        ["game_auto"] = "Auto (all games)",
        ["btn_open_folder"] = "Open Folder…",
        ["chk_group_by_folder"] = "Group by folder",
        ["lang_label"] = "Language",
        ["theme_label"] = "Theme",
        ["theme_dark"] = "Dark",
        ["theme_light"] = "Light",
        ["btn_play"] = "Play",
        ["btn_pause"] = "Pause",
        ["btn_stop"] = "Stop",
        ["btn_cancel"] = "Cancel",
        ["btn_close"] = "Close",
        ["btn_browse"] = "Browse…",
        ["lbl_volume"] = "Volume",
        ["lbl_speed"] = "Speed",
        ["lbl_balance"] = "Balance",
        ["lbl_equalizer"] = "Equalizer",
        ["lbl_loop"] = "Loop",
        ["lbl_spectrum"] = "Spectrum",
        ["lbl_night_mode"] = "Night mode compressor",
        ["btn_loop_a"] = "Set A",
        ["btn_loop_b"] = "Set B",
        ["btn_loop_clear"] = "Clear loop",
        ["eq_disabled"] = "EQ off",
        ["eq_flat"] = "EQ flat",
        ["eq_on"] = "EQ on",
        ["loop_from"] = "Loop from",
        ["loop_ab"] = "Loop",
        ["lbl_search"] = "Search:",
        ["lbl_format"] = "Format:",
        ["lbl_outdir"] = "Output folder:",
        ["st_ready"] = "Ready.",
        ["st_cancelled"] = "Cancelled.",
        ["st_playing"] = "Playing.",
        ["st_paused"] = "Paused.",
        ["st_reimport_legacy"] = "Re-import from Python AWC-Tool…",

        // AWC-Tool toolbar & views
        ["btn_scan_folder"] = "Scan folder…",
        ["btn_open_files"] = "Open files (AWC/RPF)…",
        ["btn_score"] = "Score…",
        ["btn_mission_mixes"] = "Mission Mixes…",
        ["btn_archive_contents"] = "Archive…",
        ["btn_names_game"] = "Read names from game files",
        ["btn_names_credits"] = "Songs from credits page",
        ["btn_names_import"] = "Import names…",
        ["btn_names_export"] = "Export name list…",
        ["btn_logos"] = "Station logos…",
        ["chk_group_by_station"] = "Group by radio station",
        ["chk_use_cache"] = "Use scan cache",
        ["chk_split_mixes"] = "Split station mixes at track markers",
        ["lbl_min_dur"] = "Only streams longer than (sec.):",
        ["btn_extract_sel"] = "Extract selected",
        ["btn_extract_all"] = "Extract all streams",
        ["btn_sel_flac"] = "Selected → FLAC",
        ["btn_sel_wav"] = "Selected → WAV",
        ["ctx_rename_group"] = "Rename group…",
        ["ctx_set_title_artist"] = "Set title / artist…",
        ["cue_track"] = "Track {0}",

        // Score & Branches
        ["score_title"] = "Interactive Score & Branches",
        ["score_read"] = "Read score",
        ["score_open_world"] = "Open world",
        ["score_missions"] = "Missions",
        ["score_compounds"] = "Compounds",
        ["score_activities"] = "Activities",
        ["score_places"] = "Music in places",
        ["score_menu"] = "Menu and loading screens",

        // Score export group names (Python awc_i18n "score_<group>": album tag + export folders)
        ["score_openworld"] = "Open world",
        ["score_mission"] = "Missions",
        ["score_compound"] = "Compounds",
        ["score_activity"] = "Activities",
        ["score_lbl_branch"] = "Branch:",
        ["score_btn_play_branch"] = "Play branch mix",
        ["score_btn_branch_mix"] = "Export branch mix…",
        ["score_btn_export_names"] = "Export names CSV…",
        ["score_btn_play_stem"] = "Play stem",
        ["score_btn_save_stem"] = "Save selected stems",
        ["score_chk_stems"] = "Stems only",
        ["score_packs"] = "App packs (.scorepak)…",

        // Mission Mixes
        ["mm_title"] = "Mission Mixes & Branch Builder",
        ["mm_scripts_dir"] = "Scripts folder:",
        ["mm_names_file"] = "Extra names:",
        ["mm_scan"] = "Scan scripts",
        ["mm_only_matched"] = "Only matched",
        ["mm_export_md"] = "Export Markdown…",
        ["mm_branch_preset"] = "Branch preset:",
        ["mm_btn_up"] = "Up",
        ["mm_btn_down"] = "Down",
        ["mm_btn_pause"] = "+ Pause",
        ["mm_btn_remove"] = "Remove",
        ["mm_btn_export_mix"] = "Export branch mix…",

        // RPF9 Archive Contents
        ["rpf_title"] = "RPF9 Archive Contents",
        ["rpf_read"] = "Read archive",
        ["rpf_extract_sel"] = "Extract selected",
        ["rpf_save_all"] = "Save all shown",

        // AWC-Radio
        ["radio_setup_title"] = "AWC-Radio Setup",
        ["radio_tab_live"] = "Live Radio",
        ["radio_tab_ondemand"] = "On-Demand",
        ["radio_tab_podcasts"] = "Podcasts",
        ["radio_tab_packs"] = "Android Packs",
        ["radio_content"] = "Content",
        ["radio_content_ads"] = "Adverts",
        ["radio_content_news"] = "News",
        ["radio_content_dj"] = "DJ talk",
        ["radio_content_talk"] = "Talk & shows",
        ["radio_content_jingles"] = "Jingles",
        ["radio_crossfade"] = "Crossfade (s):",
        ["radio_dj_over_songs"] = "DJ over songs",
        ["radio_epg"] = "Live Programme (EPG)",
        ["radio_info_drawer"] = "Info (I)",
        ["radio_shuffle"] = "Shuffle",
        ["radio_repeat"] = "Repeat",
        ["radio_all_songs"] = "All Songs",
        ["radio_album"] = "Soundtrack Album",
        ["radio_jukebox"] = "Rusty Anchor Jukebox",
        ["radio_export_packs"] = "Write Android packs",

        // Additional UI & Settings keys (EN)
        ["btn_clear"] = "Clear list",
        ["btn_open"] = "Open",
        ["btn_settings"] = "⚙ Settings",
        ["btn_names_menu"] = "Names & Credits",
        ["btn_clear_names"] = "Clear saved names",
        ["tab_streams"] = "Audio Browser",
        ["btn_expand_all"] = "Expand all",
        ["btn_collapse_all"] = "Collapse all",
        ["lbl_now_playing"] = "Now Playing:",
        ["ctx_remove_name"] = "Remove title / artist",
        ["set_tab_general"] = "General",
        ["set_tab_log"] = "Log",
        ["set_tab_audio_debug"] = "Audio Debug",
        ["set_tab_version"] = "Version",
        ["set_open_data"] = "Open Data Folder",
        ["set_open_log"] = "Open Log File",
        ["set_clear_log"] = "Clear Log",
        ["set_verbose"] = "Verbose diagnostic logging",
        ["set_playback_device"] = "Playback Device",
        ["theme_system"] = "System",

        // Tool stream info drawer & export options (plan sections 5-6)
        ["lbl_codec_filter"] = "Codec:",
        ["tool_info_drawer"] = "Stream info",
        ["info_kind"] = "Kind",
        ["info_channels"] = "Channels",
        ["info_rate"] = "Sample rate",
        ["info_samples"] = "Samples",
        ["info_duration"] = "Duration",
        ["info_headroom"] = "Headroom",
        ["info_peak"] = "Peak",
        ["info_loop"] = "Loop",
        ["info_play_range"] = "Play range",
        ["info_markers"] = "Markers",
        ["info_chunks"] = "Chunks & raw payloads",
        ["opt_chapters"] = "Write chapters (FLAC/MP3) and WAV cue points",
        ["opt_cover"] = "Embed station logo as cover art",
        ["opt_loops"] = "Write loop points (WAV smpl, LOOPSTART/LOOPLENGTH)",
        ["opt_replaygain"] = "Write REPLAYGAIN_* tags",
        ["opt_sidecar"] = "Write a *.awc.json sidecar next to each export",
        ["opt_headroom"] = "Apply AWC headroom",
    };

    private static readonly Dictionary<string, string> De = new(StringComparer.Ordinal)
    {
        ["app_tool_title"] = "Game Audio Tool",
        ["app_radio_title"] = "Game Audio Radio",
        ["lbl_game"] = "Spiel:",
        ["game_auto"] = "Automatisch (alle Spiele)",
        ["btn_open_folder"] = "Ordner öffnen…",
        ["chk_group_by_folder"] = "Nach Ordner gruppieren",
        ["lang_label"] = "Sprache",
        ["theme_label"] = "Design",
        ["theme_dark"] = "Dunkel",
        ["theme_light"] = "Hell",
        ["btn_play"] = "Abspielen",
        ["btn_pause"] = "Pause",
        ["btn_stop"] = "Stopp",
        ["btn_cancel"] = "Abbrechen",
        ["btn_close"] = "Schließen",
        ["btn_browse"] = "Durchsuchen…",
        ["lbl_volume"] = "Lautstärke",
        ["lbl_speed"] = "Geschwindigkeit",
        ["lbl_balance"] = "Balance",
        ["lbl_equalizer"] = "Entzerrer",
        ["lbl_loop"] = "Schleife",
        ["lbl_spectrum"] = "Spektrum",
        ["lbl_night_mode"] = "Nachtmodus-Kompressor",
        ["btn_loop_a"] = "A setzen",
        ["btn_loop_b"] = "B setzen",
        ["btn_loop_clear"] = "Schleife löschen",
        ["eq_disabled"] = "EQ aus",
        ["eq_flat"] = "EQ neutral",
        ["eq_on"] = "EQ aktiv",
        ["loop_from"] = "Schleife ab",
        ["loop_ab"] = "Schleife",
        ["lbl_search"] = "Suche:",
        ["lbl_format"] = "Format:",
        ["lbl_outdir"] = "Zielordner:",
        ["st_ready"] = "Bereit.",
        ["st_cancelled"] = "Abgebrochen.",
        ["st_playing"] = "Wiedergabe läuft.",
        ["st_paused"] = "Pausiert.",
        ["st_reimport_legacy"] = "Aus Python AWC-Tool neu importieren…",

        ["btn_scan_folder"] = "Ordner scannen…",
        ["btn_open_files"] = "Dateien öffnen (AWC/RPF)…",
        ["btn_score"] = "Score…",
        ["btn_mission_mixes"] = "Missions-Mixes…",
        ["btn_archive_contents"] = "Archiv…",
        ["btn_names_game"] = "Namen aus Spieldateien lesen",
        ["btn_names_credits"] = "Songs von der Credits-Seite",
        ["btn_names_import"] = "Namen importieren…",
        ["btn_names_export"] = "Namensliste exportieren…",
        ["btn_logos"] = "Senderlogos…",
        ["chk_group_by_station"] = "Nach Radiosender gruppieren",
        ["chk_use_cache"] = "Scan-Cache verwenden",
        ["chk_split_mixes"] = "Sender-Mixes an Track-Markern teilen",
        ["lbl_min_dur"] = "Nur Streams länger als (Sek.):",
        ["btn_extract_sel"] = "Auswahl extrahieren",
        ["btn_extract_all"] = "Alle Streams extrahieren",
        ["btn_sel_flac"] = "Auswahl → FLAC",
        ["btn_sel_wav"] = "Auswahl → WAV",
        ["ctx_rename_group"] = "Gruppe umbenennen…",
        ["ctx_set_title_artist"] = "Titel / Künstler festlegen…",
        ["cue_track"] = "Track {0}",

        ["score_title"] = "Interaktiver Score & Branches",
        ["score_read"] = "Score lesen",
        ["score_open_world"] = "Open World",
        ["score_missions"] = "Missionen",
        ["score_compounds"] = "Anlagen",
        ["score_activities"] = "Aktivitäten",
        ["score_places"] = "Musik an Orten",
        ["score_menu"] = "Menü und Ladebildschirme",

        // Score export group names (Python awc_i18n "score_<group>")
        ["score_openworld"] = "Offene Welt",
        ["score_mission"] = "Missionen",
        ["score_compound"] = "Stützpunkte",
        ["score_activity"] = "Aktivitäten",
        ["score_lbl_branch"] = "Branch:",
        ["score_btn_play_branch"] = "Branch-Mix abspielen",
        ["score_btn_branch_mix"] = "Branch-Mix exportieren…",
        ["score_btn_export_names"] = "Namen als CSV exportieren…",
        ["score_btn_play_stem"] = "Stem abspielen",
        ["score_btn_save_stem"] = "Ausgewählte Stems speichern",
        ["score_chk_stems"] = "Nur Stems",
        ["score_packs"] = "App-Pakete (.scorepak)…",

        ["mm_title"] = "Missions-Mixes & Branch-Builder",
        ["mm_scripts_dir"] = "Skript-Ordner:",
        ["mm_names_file"] = "Zusätzliche Namen:",
        ["mm_scan"] = "Skripte scannen",
        ["mm_only_matched"] = "Nur Treffer",
        ["mm_export_md"] = "Markdown exportieren…",
        ["mm_branch_preset"] = "Branch-Vorlage:",
        ["mm_btn_up"] = "Hoch",
        ["mm_btn_down"] = "Runter",
        ["mm_btn_pause"] = "+ Pause",
        ["mm_btn_remove"] = "Entfernen",
        ["mm_btn_export_mix"] = "Branch-Mix exportieren…",

        ["rpf_title"] = "RPF9-Archivinhalt",
        ["rpf_read"] = "Archiv lesen",
        ["rpf_extract_sel"] = "Auswahl extrahieren",
        ["rpf_save_all"] = "Alle angezeigten speichern",

        ["radio_setup_title"] = "AWC-Radio Einrichtung",
        ["radio_tab_live"] = "Live-Radio",
        ["radio_tab_ondemand"] = "On-Demand",
        ["radio_tab_podcasts"] = "Podcasts",
        ["radio_tab_packs"] = "Android-Pakete",
        ["radio_content"] = "Inhalte",
        ["radio_content_ads"] = "Werbung",
        ["radio_content_news"] = "Nachrichten",
        ["radio_content_dj"] = "DJ-Moderation",
        ["radio_content_talk"] = "Talk & Shows",
        ["radio_content_jingles"] = "Jingles",
        ["radio_crossfade"] = "Überblendung (s):",
        ["radio_dj_over_songs"] = "DJ über Songs",
        ["radio_epg"] = "Live-Programm (EPG)",
        ["radio_info_drawer"] = "Info (I)",
        ["radio_shuffle"] = "Zufall",
        ["radio_repeat"] = "Wiederholen",
        ["radio_all_songs"] = "Alle Songs",
        ["radio_album"] = "Soundtrack-Album",
        ["radio_jukebox"] = "Rusty Anchor Jukebox",
        ["radio_export_packs"] = "Android-Pakete schreiben",

        // Additional UI & Settings keys (DE)
        ["btn_clear"] = "Liste leeren",
        ["btn_open"] = "Öffnen",
        ["btn_settings"] = "⚙ Einstellungen",
        ["btn_names_menu"] = "Namen & Credits",
        ["btn_clear_names"] = "Gespeicherte Namen löschen",
        ["tab_streams"] = "Audio-Browser",
        ["btn_expand_all"] = "Alle aufklappen",
        ["btn_collapse_all"] = "Alle zuklappen",
        ["lbl_now_playing"] = "Wiedergabe:",
        ["ctx_remove_name"] = "Titel / Künstler entfernen",
        ["set_tab_general"] = "Allgemein",
        ["set_tab_log"] = "Protokoll",
        ["set_tab_audio_debug"] = "Audio-Debug",
        ["set_tab_version"] = "Version",
        ["set_open_data"] = "Datenordner öffnen",
        ["set_open_log"] = "Logdatei öffnen",
        ["set_clear_log"] = "Log leeren",
        ["set_verbose"] = "Ausführliche Diagnose-Protokollierung",
        ["set_playback_device"] = "Wiedergabegerät",
        ["theme_system"] = "System",

        // Tool stream info drawer & export options (plan sections 5-6)
        ["lbl_codec_filter"] = "Codec:",
        ["tool_info_drawer"] = "Stream-Info",
        ["info_kind"] = "Art",
        ["info_channels"] = "Kanäle",
        ["info_rate"] = "Abtastrate",
        ["info_samples"] = "Samples",
        ["info_duration"] = "Länge",
        ["info_headroom"] = "Headroom",
        ["info_peak"] = "Peak",
        ["info_loop"] = "Loop",
        ["info_play_range"] = "Wiedergabebereich",
        ["info_markers"] = "Marker",
        ["info_chunks"] = "Chunks & Rohdaten",
        ["opt_chapters"] = "Kapitel schreiben (FLAC/MP3) und WAV-Cuepunkte",
        ["opt_cover"] = "Senderlogo als Cover einbetten",
        ["opt_loops"] = "Loop-Punkte schreiben (WAV smpl, LOOPSTART/LOOPLENGTH)",
        ["opt_replaygain"] = "REPLAYGAIN_*-Tags schreiben",
        ["opt_sidecar"] = "Zu jedem Export eine *.awc.json-Seitendatei schreiben",
        ["opt_headroom"] = "AWC-Headroom anwenden",
    };
}
