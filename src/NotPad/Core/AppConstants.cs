using System.Collections.Frozen;

namespace NotPad.Core;

/// <summary>Every magic number and magic string in the application, in one place.</summary>
/// <remarks>
/// <para>
/// <b>Nothing anywhere else may hard-code these values.</b> The one sanctioned exception is
/// <see cref="Recording.RecordingFormat"/>, which owns the byte-level container constants
/// because they are a wire format rather than a tuning knob and must never be "adjusted".
/// </para>
/// <para>
/// The alternative — a settings file with all of this in it — was rejected outright. The
/// product requirement is a notepad "without all the settings and shit at the top", so the
/// only user-changeable state in the whole app is the four Capture submenus. Everything else
/// is a decision made here, once.
/// </para>
/// </remarks>
internal static class AppConstants
{
    internal const string APP_NAME = "NotPad";

    /// <summary>Environment override for the data folder. Used by tests and portable installs.</summary>
    internal const string DATA_DIRECTORY_ENVIRONMENT_VARIABLE = "NOTPAD_DATA_DIR";

    internal const string WINDOWS_DATA_FOLDER_NAME = "NotPad";

    /// <summary>The names the application used before it was called NotPad. Read once, to migrate; never written.</summary>
    internal const string LEGACY_WINDOWS_DATA_FOLDER_NAME = "NotpadExtra";
    internal const string LEGACY_UNIX_DATA_FOLDER_NAME = "notpadextra";
    internal const string LEGACY_DATABASE_FILE_NAME = "notpadextra.db";
    internal const string LEGACY_DATA_MARKER_FILE_NAME = ".notpadextra-data";
    internal const string LEGACY_LOG_FILE_NAME = "notpadextra.log";
    internal const string LEGACY_DATA_DIRECTORY_ENVIRONMENT_VARIABLE = "NOTPADEXTRA_DATA_DIR";

    /// <summary>In the default root: one line, the absolute path of the folder the data really lives in.</summary>
    internal const string DATA_LOCATION_FILE_NAME = "data-location.txt";

    /// <summary>In the default root: the folder a pending move is coming from. Consumed on the next start.</summary>
    internal const string DATA_MOVE_FROM_FILE_NAME = "data-move-from.txt";
    internal const string UNIX_DATA_FOLDER_NAME = "notpad";
    internal const string XDG_DATA_HOME_VARIABLE = "XDG_DATA_HOME";
    internal const string XDG_DATA_HOME_FALLBACK_RELATIVE_PATH = ".local/share";

    internal const string DATABASE_FILE_NAME = "notpad.db";
    internal const string ATTACHMENTS_DIRECTORY_NAME = "attachments";

    /// <summary>Under attachments: the untouched copy of every screenshot that has been marked up.</summary>
    internal const string ORIGINALS_DIRECTORY_NAME = "originals";
    internal const string THUMBNAILS_DIRECTORY_NAME = "thumbnails";
    internal const string TEMP_DIRECTORY_NAME = "tmp";

    /// <summary>Under the root: recordings found in <c>tmp/</c> at start, left there by a crash mid-recording.</summary>
    internal const string RECOVERED_DIRECTORY_NAME = "recovered";
    internal const string LOGS_DIRECTORY_NAME = "logs";
    internal const string LOG_FILE_NAME = "notpad.log";
    internal const string CRASH_LOG_FILE_NAME = "crash.log";

    /// <summary>Quarantine for swept orphans, under <c>tmp/</c>. A sweep moves; it never deletes.</summary>
    internal const string ORPHANS_DIRECTORY_NAME = "orphans";

    /// <summary>Where a losing autosave buffer is written when another instance won the update.</summary>
    internal const string CONFLICTS_DIRECTORY_NAME = "conflicts";

    /// <summary>
    /// Written into the data root the first time it is created. Its absence means the root was
    /// not made by this application, and the startup sweeps refuse to touch such a folder.
    /// </summary>
    /// <remarks>
    /// <c>NOTPAD_DATA_DIR</c> is accepted verbatim, so a typo can point the root at a real
    /// directory full of the user's files. The marker turns that from silent data loss into a
    /// sweep that declines to run.
    /// </remarks>
    internal const string DATA_MARKER_FILE_NAME = ".notpad-data";

    /// <summary>Idle milliseconds after the last keystroke before a note autosaves.</summary>
    internal const int AUTOSAVE_DEBOUNCE_MS = 500;

    /// <summary>Largest file the user may import as an attachment: 256 MB.</summary>
    internal const long MAX_IMPORT_BYTES = 256L * 1024 * 1024;

    /// <summary>
    /// The one routing threshold for opened files, deciding how the one editor backs them. At or below
    /// this, a file is a normal note: its text is loaded into memory (roughly two bytes per character)
    /// with attachments and syntax highlighting. Above it, the file is backed straight from disk — the
    /// editor reads, edits and searches it a line at a time with no upper limit and almost no memory,
    /// and saves back in place with no temporary copy.
    /// </summary>
    internal const long LARGE_TEXT_FILE_BYTES = 8L * 1024 * 1024;

    /// <summary>Characters per chunk while streaming a large file into the editor.</summary>
    internal const int STREAM_CHUNK_CHARS = 128 * 1024;

    /// <summary>Above this many characters the word count is skipped: counting means walking the whole text.</summary>
    internal const int WORD_COUNT_MAX_CHARS = 4 * 1024 * 1024;

    /// <summary>
    /// Largest decoded surface the application will ask an image decoder to produce:
    /// 16384 x 16384 = 268 435 456 pixels, or one gigabyte of BGRA32.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is a decompression-bomb ceiling, not a quality limit.</b> A PNG whose IHDR declares
    /// 20000 x 20000 of all-zero image data compresses to under a hundred kilobytes, so it passes
    /// <see cref="MAX_IMPORT_BYTES"/>, the magic-byte sniff and the extension check, and then asks
    /// the decoder for 1.6 GB. The byte cap cannot see that coming; only the pixel count can.
    /// </para>
    /// <para>
    /// 16384 on an edge is far beyond any screenshot — an eight-monitor 4K wall is 15360 px wide —
    /// so nothing a user of this application would legitimately attach comes close to it.
    /// </para>
    /// </remarks>
    internal const long MAX_IMAGE_PIXELS = 16384L * 16384L;

    /// <summary>Bytes read from an import to identify it. Every supported header fits well inside this.</summary>
    internal const int IMAGE_PROBE_BYTES = 64;

    /// <summary>Buffer size for every file stream the application opens over its own storage.</summary>
    internal const int FILE_STREAM_BUFFER_BYTES = 64 * 1024;

    /// <summary>Longest title or attachment display name that is stored. Longer input is truncated.</summary>
    internal const int MAX_TITLE_LENGTH = 200;

    /// <summary>The hard ceiling the capture service enforces on a requested capture delay.</summary>
    internal const int MAX_CAPTURE_DELAY_SECONDS = 10;

    internal const int THUMBNAIL_WIDTH = 160;
    internal const int THUMBNAIL_HEIGHT = 120;

    /// <summary>Long-edge cap passed to the thumbnail encoder.</summary>
    internal const int THUMBNAIL_MAX_EDGE = 160;

    /// <summary>Entries held by the in-memory thumbnail LRU before the oldest bitmap is disposed.</summary>
    internal const int THUMBNAIL_CACHE_CAPACITY = 200;

    /// <summary>
    /// Bytes of decoded frames the recording player's LRU may hold before it evicts: 64 MiB.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Sized in bytes rather than in entries on purpose.</b> An entry count costs whatever the
    /// user's monitor happens to be: thirty-two 1920x1080 frames are 253 MiB, and thirty-two
    /// 1920x540 frames from a wide dual-monitor recording are 126 MiB. A byte budget costs the
    /// same on every recording, which is the property a memory cap is supposed to have.
    /// </para>
    /// </remarks>
    internal const long DECODED_FRAME_CACHE_BYTES = 64L * 1024 * 1024;

    /// <summary>
    /// Entry ceiling on the same cache, applied alongside <see cref="DECODED_FRAME_CACHE_BYTES"/>.
    /// </summary>
    /// <remarks>
    /// Whichever bound is reached first evicts. The byte budget is the binding one at any
    /// realistic frame size — 64 MiB is eight 1080p frames — and this stops a recording of a tiny
    /// region from filling the cache with thousands of entries whose bookkeeping costs more than
    /// their pixels.
    /// </remarks>
    internal const int DECODED_FRAME_CACHE_CAPACITY = 32;

    /// <summary>Default and maximum row count for a note list query. There is no unbounded list query.</summary>
    internal const int NOTE_LIST_PAGE_SIZE = 200;

    /// <summary>
    /// Tabs restored at startup. Deliberately far above <see cref="NOTE_LIST_PAGE_SIZE"/>.
    /// </summary>
    /// <remarks>
    /// The side panel pages, so a note beyond its page is one click away. A tab does not: a note
    /// dropped from the restore keeps <c>is_open = 1</c> for ever, is never shown, and its
    /// <c>tab_order</c> then collides with every new tab. Restoring all of them and warning past
    /// this ceiling is the behaviour that matches "open until you close it".
    /// </remarks>
    internal const int MAX_OPEN_TABS = 500;

    /// <summary>Attachment rows returned for one note. Bounds a panel that has no virtualisation.</summary>
    internal const int MAX_ATTACHMENTS_PER_NOTE = 2000;

    /// <summary>Attachment thumbnails decoded at once when a note's panel loads.</summary>
    /// <remarks>
    /// Bounded rather than unbounded: forty concurrent full-resolution decodes is a lot of
    /// transient native memory, and bounded rather than serial because one at a time makes a
    /// screenshot-heavy note paint its tiles over several seconds.
    /// </remarks>
    internal const int THUMBNAIL_LOAD_CONCURRENCY = 4;

    internal const string DEFAULT_LANGUAGE_ID = "plaintext";
    internal const string DEFAULT_ENCODING_NAME = "utf-8";
    internal const string UNTITLED_NOTE_TITLE = "Untitled";
    internal const int DEFAULT_EDITOR_FONT_SIZE = 13;
    internal const int MIN_EDITOR_FONT_SIZE = 7;
    internal const int MAX_EDITOR_FONT_SIZE = 48;

    /// <summary>The largest size a font on part of a note can have, in points.</summary>
    internal const int MAX_FORMAT_FONT_SIZE = 96;

    /// <summary>Spaces the editor inserts for one indent level.</summary>
    internal const int EDITOR_INDENTATION_SIZE = 4;

    internal const double DEFAULT_SIDE_PANEL_WIDTH = 260d;

    /// <summary>Narrowest side panel a restored layout may ask for. Anything less is discarded.</summary>
    internal const double MIN_SIDE_PANEL_WIDTH = 120d;

    /// <summary>How a stored timestamp is shown in a list or on a tile.</summary>
    internal const string DISPLAY_TIMESTAMP_FORMAT = "yyyy-MM-dd HH:mm";

    /// <summary>How a same-session save time is shown in the status bar.</summary>
    internal const string DISPLAY_TIME_FORMAT = "HH:mm:ss";

    /// <summary>The Screenshot chord, for any message that has to name it.</summary>
    /// <remarks>
    /// The <c>Gesture</c> in <c>MainWindow.axaml</c> and the literal in the Capture menu header
    /// remain the source of truth for the in-window path — a XAML attribute cannot reference a
    /// constant. This is the spelling every C# message uses, so a message that reports a chord the
    /// system-wide registration could not take has one place to be changed rather than several.
    /// </remarks>
    internal const string SHORTCUT_SCREENSHOT = "Ctrl+Shift+1";

    /// <summary>The Start/Stop Recording chord, for any message that has to name it.</summary>
    internal const string SHORTCUT_TOGGLE_RECORDING = "Ctrl+Shift+2";

    /// <summary>Opens or hides the floating quick-note box, from any application.</summary>
    internal const string SHORTCUT_QUICK_CAPTURE = "Ctrl+Shift+3";

    /// <summary>Title of the note quick capture appends to when no other target is chosen.</summary>
    internal const string INBOX_NOTE_TITLE = "Inbox";

    /// <summary>A note whose title starts with this is a template; the rest of the title is the template's name.</summary>
    internal const string TEMPLATE_TITLE_PREFIX = "Template: ";

    /// <summary>The template a new daily note is created from: the note titled <c>Template: Daily</c>.</summary>
    internal const string DAILY_TEMPLATE_NAME = "Daily";

    /// <summary>Title of a daily note, formatted from the local date with the invariant culture.</summary>
    internal const string DAILY_NOTE_TITLE_FORMAT = "yyyy-MM-dd";

    /// <summary>What <c>{{date}}</c> expands to in a template.</summary>
    internal const string TEMPLATE_DATE_FORMAT = "yyyy-MM-dd";

    /// <summary>What <c>{{time}}</c> expands to in a template.</summary>
    internal const string TEMPLATE_TIME_FORMAT = "HH:mm";

    /// <summary>Most templates listed for one lookup.</summary>
    internal const int MAX_TEMPLATES = 100;

    /// <summary>Versions kept per note; older ones are pruned in the same transaction that adds a new one.</summary>
    internal const int MAX_NOTE_VERSIONS_PER_NOTE = 50;

    /// <summary>Minimum minutes between two autosave snapshots of the same note.</summary>
    internal const int NOTE_VERSION_INTERVAL_MINUTES = 10;

    /// <summary>A pre-image longer than this is not snapshotted: history must not double the size of huge notes.</summary>
    internal const int MAX_NOTE_VERSION_CHARS = 2_000_000;

    /// <summary>Shown for <c>RewriteOutcome.LinkedFile</c>: a store-side rewrite refused a note bound to a file.</summary>
    internal const string REWRITE_LINKED_FILE_MESSAGE = "That note is linked to a file; open it to change it.";

    /// <summary>Shown for <c>RewriteOutcome.TooLargeToKeep</c>: the current text was too large to keep as a version.</summary>
    internal const string REWRITE_TOO_LARGE_MESSAGE = "That note is too large to keep a copy of its current text; nothing was changed.";

    /// <summary>Versions older than this many days are pruned at startup, beyond the newest few per note.</summary>
    internal const int NOTE_VERSION_RETENTION_DAYS = 365;

    /// <summary>Versions per note the retention pruning always keeps, however old.</summary>
    internal const int NOTE_VERSION_RETENTION_KEEP = 10;

    /// <summary>Rows deleted per retention pruning statement.</summary>
    internal const int NOTE_VERSION_PRUNE_BATCH = 5_000;

    /// <summary>Versions the history window lists for one note.</summary>
    internal const int MAX_VERSIONS_LISTED = 50;

    /// <summary>Above this many lines on either side the history diff refuses and says so.</summary>
    internal const int MAX_DIFF_LINES = 20_000;

    /// <summary>Most todos the Todos panel lists for one note.</summary>
    internal const int MAX_TODOS_PER_NOTE = 500;

    /// <summary>Notes returned by an exact title lookup.</summary>
    internal const int MAX_TITLE_MATCHES = 20;

    /// <summary>Most note folders. Folders are flat: a note is unfiled or in exactly one.</summary>
    internal const int MAX_FOLDERS = 200;

    /// <summary>Longest folder name, after trimming.</summary>
    internal const int MAX_FOLDER_NAME_LENGTH = 100;

    /// <summary>Time one regular-expression match may take in find/replace before it is abandoned.</summary>
    internal const int REGEX_MATCH_TIMEOUT_MS = 250;

    /// <summary>Time a whole-document pattern count or replace-all may take before it stops.</summary>
    internal const int REGEX_TOTAL_BUDGET_MS = 1_500;

    /// <summary>Under the data root: the words the user added to the spelling dictionary, one per line.</summary>
    internal const string USER_DICTIONARY_FILE_NAME = "user-dictionary.txt";

    /// <summary>Most words the user dictionary holds.</summary>
    internal const int MAX_USER_WORDS = 10_000;

    /// <summary>Longest word the user dictionary accepts.</summary>
    internal const int MAX_USER_WORD_LENGTH = 100;

    /// <summary>Characters of one line that spell check scans; the rest of a long line is not checked.</summary>
    internal const int MAX_SPELL_LINE_CHARS = 2_000;

    /// <summary>Lines whose spelling results the editor caches.</summary>
    internal const int SPELL_LINE_CACHE_SIZE = 1_024;

    /// <summary>Most suggestions offered for one misspelt word.</summary>
    internal const int MAX_SPELL_SUGGESTIONS = 5;

    /// <summary>Time allowed to find suggestions for one misspelt word.</summary>
    internal const int SPELL_SUGGEST_TIME_LIMIT_MS = 400;

    /// <summary>Accumulated Ctrl+wheel delta that makes one zoom step.</summary>
    internal const double WHEEL_ZOOM_NOTCH = 1.0;

    /// <summary>Notes one folder-sync pass looks at; the rest wait for the next pass.</summary>
    internal const int MAX_SYNC_NOTES_PER_PASS = 200;

    /// <summary>Seconds between periodic folder-sync passes.</summary>
    internal const int SYNC_PASS_INTERVAL_SECONDS = 60;

    /// <summary>Quiet period after a local save before a requested folder-sync pass runs.</summary>
    internal const int SYNC_REQUEST_DEBOUNCE_MS = 5_000;

    /// <summary>Inside the sync folder: where the other side of a two-sided edit is written.</summary>
    internal const string SYNC_CONFLICTS_DIRECTORY_NAME = ".notpad-conflicts";

    internal const string SYNC_FILE_EXTENSION = ".md";

    /// <summary>Largest file folder sync reads back from disk: 64 MB.</summary>
    internal const int MAX_SYNC_FILE_BYTES = 64 * 1024 * 1024;

    /// <summary>How long shutdown waits for a running folder-sync pass to stop.</summary>
    internal const int SYNC_STOP_WAIT_MS = 3_000;

    /// <summary>The local time stamped into a sync conflict file's name.</summary>
    internal const string SYNC_CONFLICT_TIMESTAMP_FORMAT = "yyyy-MM-dd HHmmss";

    /// <summary>The quick notes panel on the right of the editor. Not resizable: it holds short jots.</summary>
    internal const double QUICK_NOTES_PANEL_WIDTH = 280d;

    /// <summary>How many of the newest attachments the quick-note box offers for dragging in.</summary>
    internal const int QUICK_CAPTURE_RECENT_ATTACHMENTS = 6;

    /// <summary>The most quick notes the panel lists for one note: the newest ones; the panel says how many were left out.</summary>
    internal const int MAX_QUICK_NOTES_PER_NOTE = 5_000;

    /// <summary>Under the data root: the unsent text of the quick-note box, so a crash never loses it.</summary>
    internal const string QUICK_NOTE_DRAFT_FILE_NAME = "quick-note-draft.txt";

    /// <summary>Quiet period after typing in the quick-note box before the draft is written.</summary>
    internal const int QUICK_NOTE_DRAFT_DEBOUNCE_MS = 400;

    /// <summary>Notes the quick-note box remembers as recent targets.</summary>
    internal const int QUICK_CAPTURE_MAX_RECENT_TARGETS = 5;

    /// <summary>Monitors whose quick-note box size and position are remembered.</summary>
    internal const int MAX_QUICK_CAPTURE_PLACEMENTS = 8;

    /// <summary>Width of the quick-note box before the user resizes it.</summary>
    internal const double QUICK_CAPTURE_DEFAULT_WIDTH = 560d;

    /// <summary>Narrowest the quick-note box can be resized to.</summary>
    internal const double QUICK_CAPTURE_MIN_WIDTH = 360d;

    /// <summary>Shortest the quick-note box can be.</summary>
    internal const double QUICK_CAPTURE_MIN_HEIGHT = 150d;

    /// <summary>Share of the monitor's working-area height the quick-note box may grow to with its text.</summary>
    internal const double QUICK_CAPTURE_MAX_HEIGHT_FRACTION = 0.6d;

    /// <summary>Quiet period after typing in the quick notes filter before the cards are filtered.</summary>
    internal const int QUICK_NOTES_FILTER_DEBOUNCE_MS = 120;

    /// <summary>Seconds between refreshes of the "N min ago" text on quick-note cards.</summary>
    internal const int QUICK_NOTES_AGE_REFRESH_SECONDS = 30;

    /// <summary>Takes back the last quick note sent, or the last quick note deleted.</summary>
    internal const string QUICK_NOTE_UNDO_GESTURE = "Ctrl+Z";

    /// <summary>Sends the quick note and hides the box.</summary>
    internal const string SHORTCUT_QUICK_CAPTURE_SEND_AND_CLOSE = "Ctrl+Enter";

    /// <summary>Opens the quick-note box's target picker (Inbox, beside the open note, recent or any note).</summary>
    internal const string SHORTCUT_QUICK_CAPTURE_PICK_TARGET = "Ctrl+T";

    /// <summary>The command line that opens the quick-note box in the running NotPad, for a desktop shortcut.</summary>
    internal const string QUICK_NOTE_COMMAND_LINE_HINT = "notpad --quick-note";

    /// <summary>What a generated Playwright test is called: <c>Actions1.spec.ts</c>.</summary>
    /// <remarks>
    /// A compound suffix rather than an extension. Playwright's default <c>testMatch</c> is
    /// <c>**/*.@(spec|test).?(c|m)[jt]s?(x)</c>, so a file called <c>Actions1.ts</c> is not picked
    /// up by <c>npx playwright test</c> at all and the user is left wondering why nothing ran.
    /// </remarks>
    internal const string BROWSER_ACTIONS_SCRIPT_SUFFIX = ".spec.ts";

    /// <summary>What the raw step list beside a generated test is called: <c>Actions1.actions.json</c>.</summary>
    internal const string BROWSER_ACTIONS_JSON_SUFFIX = ".actions.json";

    internal const string RECORDING_EXTENSION = ".nxrec";

    /// <summary>Stored extension for a generic file whose own extension is empty or blocked.</summary>
    internal const string GENERIC_FILE_EXTENSION = ".dat";

    /// <summary>Under <c>tmp/</c>: attachments staged under their display names for a clipboard copy.</summary>
    internal const string CLIPBOARD_STAGING_DIRECTORY_NAME = "clipboard";

    internal const string GENERIC_FILE_CONTENT_TYPE = "application/octet-stream";

    /// <summary>Longest extension a stored attachment name may carry.</summary>
    internal const int MAX_STORED_EXTENSION_LENGTH = 8;

    /// <summary>Extensions never stored under their own name, so nothing under <c>attachments/</c> is shell-executable.</summary>
    internal static readonly FrozenSet<string> BlockedAttachmentExtensions =
        FrozenSet.ToFrozenSet(
            [".exe", ".com", ".bat", ".cmd", ".ps1", ".msi", ".scr", ".vbs", ".js", ".jar", ".sh", ".pif", ".lnk", ".reg"],
            StringComparer.OrdinalIgnoreCase);
    internal const string RECORDING_CONTENT_TYPE = "application/x-nxrec";

    internal const string MP4_EXTENSION = ".mp4";

    internal const string MP4_CONTENT_TYPE = "video/mp4";
    internal const string PNG_EXTENSION = ".png";
    internal const string PNG_CONTENT_TYPE = "image/png";

    internal const string META_KEY_ACTIVE_NOTE_ID = "active_note_id";
    internal const string META_KEY_MAIN_WINDOW_BOUNDS = "main_window_bounds";
    internal const string META_KEY_VIEWER_WINDOW_BOUNDS = "viewer_window_bounds";
    internal const string META_KEY_SIDE_PANEL_WIDTH = "side_panel_width";
    internal const string META_KEY_SIDE_PANEL_VISIBLE = "side_panel_visible";
    internal const string META_KEY_QUICK_NOTES_VISIBLE = "quick_notes_visible";
    internal const string META_KEY_EDITOR_FONT_SIZE = "editor_font_size";
    internal const string META_KEY_EDITOR_LINE_NUMBERS = "editor_line_numbers";

    /// <summary>The function column beside the line numbers: "0" hides it; missing or anything else shows it.</summary>
    internal const string META_KEY_EDITOR_FUNCTION_COLUMN = "editor_function_column";

    internal const string META_KEY_EDITOR_MONOSPACE = "editor_monospace";
    internal const string META_KEY_EDITOR_BACKGROUND = "editor_background";
    internal const string META_KEY_FUNCTION_COLORS = "function_colors";
    internal const string META_KEY_EDITOR_LOOK = "editor_look";

    /// <summary>Prefix of the app_meta key holding one note's fonts (the key ends with the note id).</summary>
    internal const string META_KEY_NOTE_FORMAT_PREFIX = "note_format:";
    internal const string META_KEY_ALWAYS_ON_TOP = "always_on_top";
    internal const string META_KEY_THEME_VARIANT = "theme_variant";
    internal const string META_KEY_CAPTURE_OPTIONS = "capture_options";
    internal const string META_KEY_XWAYLAND_BANNER_DISMISSED = "xwayland_banner_dismissed";
    internal const string META_KEY_INBOX_NOTE_ID = "inbox_note_id";
    internal const string META_KEY_NOTES_PREFERENCES = "notes_preferences";
    internal const string META_KEY_RIGHT_PANEL_TAB = "right_panel_tab";
    internal const string META_KEY_SYNC_PREFERENCES = "sync_preferences";
    internal const string META_KEY_NOTE_LIST_SCOPE = "note_list_scope";
    internal const string META_KEY_SPELLING_PREFERENCES = "spelling_preferences";

    /// <summary>When the version-history retention pruning last ran. It runs at most once a day.</summary>
    internal const string META_KEY_NOTE_VERSION_MAINTENANCE_UTC = "note_version_maintenance_utc";

    /// <summary>
    /// The XDG ScreenCast portal's <c>restore_token</c>, so a Wayland user approves the
    /// screen-share dialog once rather than before every recording.
    /// </summary>
    /// <remarks>
    /// A portal handle, not a credential: it identifies a permission the user already granted to
    /// their own desktop portal and is meaningless anywhere else. It lives here rather than in a
    /// file of its own so that deleting the data folder forgets it along with everything else.
    /// </remarks>
    internal const string META_KEY_SCREENCAST_RESTORE_TOKEN = "screencast_restore_token";

    private const string WINDOWS_EDITOR_FONT_FAMILY = "Cascadia Mono,Consolas,Courier New,monospace";

    /// <summary>
    /// The writing font: the same face as the chrome, so a note reads like a page and not like a
    /// terminal. Inter ships with the application; the rest is the fallback chain per platform.
    /// </summary>
    internal const string PROPORTIONAL_EDITOR_FONT_FAMILY = "fonts:Inter#Inter,Segoe UI,Noto Sans,DejaVu Sans,sans-serif";
    private const string UNIX_EDITOR_FONT_FAMILY = "DejaVu Sans Mono,Liberation Mono,Noto Sans Mono,monospace";

    /// <summary>Image extensions the importer accepts, and the only extensions a stored image may carry.</summary>
    /// <remarks>
    /// <para>
    /// The extension alone is never trusted — <see cref="Imaging.ImageProbe"/> sniffs the magic
    /// bytes and rejects a file whose content disagrees with its name. This set exists so that
    /// the name a file is stored under can be validated against a closed list, which is what
    /// makes the path-traversal guard in the file store a whitelist rather than a blacklist.
    /// </para>
    /// </remarks>
    internal static readonly FrozenSet<string> AllowedImageExtensions =
        FrozenSet.ToFrozenSet([".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Every extension a file inside <c>attachments/</c> is allowed to have.</summary>
    internal static readonly FrozenSet<string> AllowedAttachmentExtensions =
        FrozenSet.ToFrozenSet([".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", RECORDING_EXTENSION], StringComparer.OrdinalIgnoreCase);

    /// <summary>Comma-separated monospace font stack for the editor, chosen for the current OS.</summary>
    internal static string DefaultEditorFontFamily =>
        OperatingSystem.IsWindows() ? WINDOWS_EDITOR_FONT_FAMILY : UNIX_EDITOR_FONT_FAMILY;
}
