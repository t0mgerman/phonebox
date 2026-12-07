using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PhoneBox.Agent;

public sealed partial class SessionMonitor
{
    private const int CopilotChatDiscoveryIntervalMs = 30_000;
    private const int CopilotChatMaxSessions = 50;
    private const int CopilotChatHeadBytes = 16 * 1024;
    private const int CopilotChatTailBytes = 128 * 1024;
    private const int CopilotCliWorkspaceMaxChars = 16 * 1024;
    private static readonly TimeSpan CopilotChatWindow = TimeSpan.FromHours(3);
    private static readonly TimeSpan CopilotChatWorkingWindow = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan CopilotChatAttentionWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan CopilotCliWorkingWindow = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan CopilotCliAttentionWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan CopilotCliTitleCreationTolerance = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CopilotCliTitleActivityTolerance = TimeSpan.FromMinutes(15);

    private sealed record CopilotChatCandidate(string FilePath, string WorkspaceDir, bool EmptyWindow);
    private sealed record CopilotChatWorkspaceCache(DateTime LastWriteUtc, long Length, string ProjectName);
    private readonly record struct CopilotChatTurn(bool Open, bool PendingConfirmation);
    private sealed record CopilotCliCandidate(string EventsPath, string SessionDir);
    private sealed record CopilotCliWorkspaceCache(DateTime LastWriteUtc, long Length, string ProjectName, string? Cwd);
    private sealed record CopilotCliTitleEntry(string WorkspacePath, DateTime CreatedUtc, DateTime LastMessageUtc, string Title);

    private readonly ConcurrentDictionary<string, CopilotChatWorkspaceCache> _copilotChatWorkspaces =
        new(StringComparer.OrdinalIgnoreCase);
    private string? _copilotChatDiscoveryKey;
    private long _nextCopilotChatDiscovery;
    private CopilotChatCandidate[] _copilotChatCandidates = [];
    private readonly ConcurrentDictionary<string, CopilotCliWorkspaceCache> _copilotCliWorkspaces =
        new(StringComparer.OrdinalIgnoreCase);
    private string? _copilotCliDiscoveryRoot;
    private long _nextCopilotCliDiscovery;
    private CopilotCliCandidate[] _copilotCliCandidates = [];
    private readonly object _copilotCliTitleCacheLock = new();
    private string? _copilotCliTitleCacheKey;
    private long _nextCopilotCliTitleRefresh;
    private CopilotCliTitleEntry[] _copilotCliTitleEntries = [];

    /// <summary>
    /// Recent VS Code Copilot Chat sessions. The JSONL records can contain full conversation bodies; only the
    /// workspace basename, model identifier, optional custom title, file times and turn state are retained.
    /// </summary>
    internal IEnumerable<AgentSession> ReadCopilotChat(string? userDirectory = null, bool titles = false)
    {
        string[] userDirs = userDirectory is null ? GetVsCodeUserDirectories().ToArray() : [userDirectory];
        var discoveryKey = string.Join('|', userDirs);
        var cutoffUtc = DateTime.UtcNow - CopilotChatWindow;

        if (_copilotChatDiscoveryKey != discoveryKey || Environment.TickCount64 >= _nextCopilotChatDiscovery)
        {
            var candidates = new List<(DateTime LastWriteUtc, CopilotChatCandidate Candidate)>();
            foreach (var dir in userDirs)
                DiscoverCopilotChatSessions(dir, cutoffUtc, candidates);

            _copilotChatCandidates = candidates
                .OrderByDescending(entry => entry.LastWriteUtc)
                .Take(CopilotChatMaxSessions)
                .Select(entry => entry.Candidate)
                .ToArray();
            _copilotChatDiscoveryKey = discoveryKey;
            _nextCopilotChatDiscovery = Environment.TickCount64 + CopilotChatDiscoveryIntervalMs;
        }

        var sessions = new List<AgentSession>();
        foreach (var candidate in _copilotChatCandidates)
        {
            try
            {
                var info = new FileInfo(candidate.FilePath);
                if (!info.Exists || info.LastWriteTimeUtc < cutoffUtc)
                    continue;

                var project = candidate.EmptyWindow ? "VS Code (Empty Window)" : ResolveCopilotChatWorkspace(candidate.WorkspaceDir);
                var session = ParseCopilotChatJsonl(
                    candidate.FilePath,
                    Path.GetFileNameWithoutExtension(candidate.FilePath),
                    project,
                    info.LastWriteTimeUtc,
                    info.CreationTimeUtc,
                    titles);
                if (session is not null)
                    sessions.Add(session);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // A session can be removed or appended while this pass reads it; try it on the next poll.
            }
        }

        return sessions;
    }

    internal void ClearCopilotChatCache()
    {
        _copilotChatWorkspaces.Clear();
        _copilotChatCandidates = [];
        _copilotChatDiscoveryKey = null;
        _nextCopilotChatDiscovery = 0;
        _copilotCliWorkspaces.Clear();
        _copilotCliCandidates = [];
        _copilotCliDiscoveryRoot = null;
        _nextCopilotCliDiscovery = 0;
        ClearCopilotCliTitleCache();
    }

    /// <summary>
    /// Recent Copilot harness sessions. Event records can contain conversation bodies; only the session id,
    /// workspace basename, model, optional custom title, file times and turn/permission state are retained.
    /// </summary>
    internal IEnumerable<AgentSession> ReadCopilotCli(
        string? copilotHome = null,
        bool titles = false,
        string? vscodeUserDirectory = null)
    {
        var home = ResolveCopilotHome(
            copilotHome ?? Environment.GetEnvironmentVariable("COPILOT_HOME"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var sessionRoot = Path.Combine(home, "session-state");
        var cutoffUtc = DateTime.UtcNow - CopilotChatWindow;
        var vscodeUserDirectories = vscodeUserDirectory is null
            ? GetVsCodeUserDirectories().ToArray()
            : [vscodeUserDirectory];
        var titleEntries = titles ? GetCopilotCliTitleEntries(vscodeUserDirectories) : [];
        if (!titles)
            ClearCopilotCliTitleCache();

        if (!string.Equals(_copilotCliDiscoveryRoot, sessionRoot, StringComparison.OrdinalIgnoreCase)
            || Environment.TickCount64 >= _nextCopilotCliDiscovery)
        {
            var candidates = new List<(DateTime LastWriteUtc, CopilotCliCandidate Candidate)>();
            DiscoverCopilotCliSessions(sessionRoot, cutoffUtc, candidates);
            _copilotCliCandidates = candidates
                .OrderByDescending(entry => entry.LastWriteUtc)
                .Take(CopilotChatMaxSessions)
                .Select(entry => entry.Candidate)
                .ToArray();
            _copilotCliDiscoveryRoot = sessionRoot;
            _nextCopilotCliDiscovery = Environment.TickCount64 + CopilotChatDiscoveryIntervalMs;
        }

        var sessions = new List<AgentSession>();
        foreach (var candidate in _copilotCliCandidates)
        {
            try
            {
                var info = new FileInfo(candidate.EventsPath);
                if (!info.Exists || info.Length == 0 || info.LastWriteTimeUtc < cutoffUtc)
                    continue;

                var (project, cwd) = ResolveCopilotCliWorkspace(candidate.SessionDir);
                var cachedTitle = titles
                    ? FindCopilotCliCachedTitle(titleEntries, cwd, info.CreationTimeUtc, info.LastWriteTimeUtc)
                    : null;
                var session = ParseCopilotCliEvents(
                    candidate.EventsPath,
                    candidate.SessionDir,
                    Path.GetFileName(candidate.SessionDir),
                    project,
                    info.LastWriteTimeUtc,
                    info.CreationTimeUtc,
                    titles,
                    cachedTitle);
                if (session is not null)
                    sessions.Add(session);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // A session can be removed or appended while this pass reads it; try it on the next poll.
            }
        }

        return sessions;
    }

    internal static string ResolveCopilotHome(string? copilotHome, string userHome) =>
        string.IsNullOrEmpty(copilotHome) ? Path.Combine(userHome, ".copilot") : copilotHome;

    private CopilotCliTitleEntry[] GetCopilotCliTitleEntries(string[] userDirectories)
    {
        var cacheKey = string.Join('|', userDirectories);
        lock (_copilotCliTitleCacheLock)
        {
            if (_copilotCliTitleCacheKey == cacheKey
                && Environment.TickCount64 < _nextCopilotCliTitleRefresh)
                return _copilotCliTitleEntries;

            var entries = new List<CopilotCliTitleEntry>();
            foreach (var userDirectory in userDirectories)
            {
                var workspaceStorage = Path.Combine(userDirectory, "workspaceStorage");
                try
                {
                    if (!Directory.Exists(workspaceStorage))
                        continue;

                    foreach (var workspaceDirectory in Directory.EnumerateDirectories(workspaceStorage))
                    {
                        var workspacePath = ReadVsCodeWorkspacePath(workspaceDirectory);
                        var databasePath = Path.Combine(workspaceDirectory, "state.vscdb");
                        if (workspacePath is null || !File.Exists(databasePath))
                            continue;

                        ReadCopilotCliTitleIndex(databasePath, workspacePath, entries);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.LogDebug("VS Code session title cache unavailable: {Msg}", ex.Message);
                }
            }

            _copilotCliTitleEntries = entries.ToArray();
            _copilotCliTitleCacheKey = cacheKey;
            _nextCopilotCliTitleRefresh = Environment.TickCount64 + CopilotChatDiscoveryIntervalMs;
            return _copilotCliTitleEntries;
        }
    }

    private void ReadCopilotCliTitleIndex(
        string databasePath,
        string workspacePath,
        List<CopilotCliTitleEntry> entries)
    {
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString();
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM ItemTable WHERE key = $key";
            command.Parameters.AddWithValue("$key", "chat.ChatSessionStore.index");
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return;

            var rawValue = reader.GetValue(0);
            var json = rawValue switch
            {
                string text => text,
                byte[] bytes => Encoding.UTF8.GetString(bytes),
                _ => null,
            };
            if (json is not null)
                ParseCopilotCliTitleIndex(json, workspacePath, entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or JsonException)
        {
            log.LogDebug("VS Code session title database unavailable: {Msg}", ex.Message);
        }
    }

    private string? ReadVsCodeWorkspacePath(string workspaceDirectory)
    {
        var metadataPath = Path.Combine(workspaceDirectory, "workspace.json");
        try
        {
            using var stream = new FileStream(
                metadataPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            var rawUri = TryFindStringProperty(root, "folder", out var folder) ? folder
                : TryFindStringProperty(root, "workspace", out var workspace) ? workspace
                : null;
            return string.IsNullOrWhiteSpace(rawUri) ? null : DecodeVsCodeUri(rawUri!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log.LogDebug("VS Code workspace metadata unavailable: {Msg}", ex.Message);
            return null;
        }
    }

    private static void ParseCopilotCliTitleIndex(
        string json,
        string workspacePath,
        List<CopilotCliTitleEntry> entries)
    {
        using var document = JsonDocument.Parse(json);
        AddCopilotCliTitleIndexEntries(document.RootElement, workspacePath, entries);
    }

    private static void AddCopilotCliTitleIndexEntries(
        JsonElement element,
        string workspacePath,
        List<CopilotCliTitleEntry> entries)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryFindStringProperty(element, "sessionId", out var sessionId)
                && sessionId?.StartsWith("agent-host-copilotcli:/", StringComparison.Ordinal) == true)
            {
                if (TryFindStringProperty(element, "title", out var title)
                    && !string.IsNullOrWhiteSpace(title)
                    && element.TryGetProperty("timing", out var timing)
                    && timing.ValueKind == JsonValueKind.Object
                    && TryGetUnixTime(timing, "created", out var createdUtc)
                    && TryGetUnixTime(element, "lastMessageDate", out var lastMessageUtc)
                    && lastMessageUtc >= DateTime.UtcNow - CopilotChatWindow)
                    entries.Add(new CopilotCliTitleEntry(workspacePath, createdUtc, lastMessageUtc, title!));
                return;
            }

            foreach (var property in element.EnumerateObject())
                AddCopilotCliTitleIndexEntries(property.Value, workspacePath, entries);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                AddCopilotCliTitleIndexEntries(item, workspacePath, entries);
        }
    }

    private static bool TryGetUnixTime(JsonElement element, string propertyName, out DateTime utc)
    {
        utc = default;
        if (!element.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt64(out var milliseconds))
            return false;

        try
        {
            utc = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime;
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static string? FindCopilotCliCachedTitle(
        IEnumerable<CopilotCliTitleEntry> entries,
        string? cwd,
        DateTime createdUtc,
        DateTime lastWriteUtc)
    {
        if (string.IsNullOrWhiteSpace(cwd))
            return null;

        var workspacePath = NormalizeCopilotCliWorkspacePath(cwd);
        var matches = entries
            .Where(entry => string.Equals(
                NormalizeCopilotCliWorkspacePath(entry.WorkspacePath),
                workspacePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            .Select(entry => new
            {
                entry.Title,
                CreatedDifference = (entry.CreatedUtc - createdUtc).Duration(),
                ActivityDifference = (entry.LastMessageUtc - lastWriteUtc).Duration(),
            })
            .Where(match => match.CreatedDifference <= CopilotCliTitleCreationTolerance
                && match.ActivityDifference <= CopilotCliTitleActivityTolerance)
            .OrderBy(match => match.CreatedDifference + match.ActivityDifference)
            .Take(2)
            .ToArray();

        if (matches.Length == 0
            || matches.Length > 1
                && matches[1].CreatedDifference + matches[1].ActivityDifference
                    - matches[0].CreatedDifference - matches[0].ActivityDifference < TimeSpan.FromMinutes(1))
            return null;

        return matches[0].Title;
    }

    private static string NormalizeCopilotCliWorkspacePath(string path)
    {
        var decoded = DecodeVsCodeUri(path).TrimEnd('/', '\\');
        try { return Path.GetFullPath(decoded).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return decoded;
        }
    }

    private void ClearCopilotCliTitleCache()
    {
        lock (_copilotCliTitleCacheLock)
        {
            _copilotCliTitleEntries = [];
            _copilotCliTitleCacheKey = null;
            _nextCopilotCliTitleRefresh = 0;
        }
    }

    private static void DiscoverCopilotCliSessions(
        string sessionRoot,
        DateTime cutoffUtc,
        List<(DateTime LastWriteUtc, CopilotCliCandidate Candidate)> candidates)
    {
        try
        {
            if (!Directory.Exists(sessionRoot))
                return;

            foreach (var sessionDir in Directory.EnumerateDirectories(sessionRoot))
            {
                var eventsPath = Path.Combine(sessionDir, "events.jsonl");
                var info = new FileInfo(eventsPath);
                if (!info.Exists || info.Length == 0 || info.LastWriteTimeUtc < cutoffUtc)
                    continue;
                candidates.Add((info.LastWriteTimeUtc, new CopilotCliCandidate(eventsPath, sessionDir)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A single unavailable session directory must not stop other channels from being scanned.
        }
    }

    private AgentSession? ParseCopilotCliEvents(
        string eventsPath,
        string sessionDirectory,
        string sessionId,
        string project,
        DateTime lastWriteUtc,
        DateTime creationUtc,
        bool titles,
        string? cachedTitle)
    {
        using var stream = new FileStream(
            eventsPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        var head = ReadCopilotChatLines(stream, 0, CopilotChatHeadBytes, skipFirstPartialLine: false);
        var tailOffset = Math.Max(0, stream.Length - CopilotChatTailBytes);
        var tail = tailOffset == 0
            ? head
            : ReadCopilotChatLines(stream, tailOffset, CopilotChatTailBytes, skipFirstPartialLine: true);
        var (model, eventTitle, hasTitleEvent) = ReadCopilotCliMetadata(head.Concat(tail), titles);
        var title = titles
            ? CleanTitle(cachedTitle ?? (hasTitleEvent ? eventTitle : ReadCopilotCliStoredTitle(sessionDirectory)))
            : null;
        var state = CopilotCliState(tail, lastWriteUtc, DateTime.UtcNow);
        var shortId = sessionId.Length > 4 ? sessionId[..4] : sessionId;

        return new AgentSession(
            Id: "copilot-cli:" + sessionId,
            Tool: "copilot-cli",
            Name: $"{project.ToLowerInvariant()}-{shortId}",
            Project: project,
            Status: state switch { "working" => "busy", "attention" => "waiting", _ => "idle" },
            WaitingFor: state == "attention" ? "permission" : null,
            Since: new DateTimeOffset(lastWriteUtc).ToUnixTimeMilliseconds(),
            StartedAt: new DateTimeOffset(creationUtc).ToUnixTimeMilliseconds(),
            Model: NormalizeCopilotChatModel(model),
            Title: title);
    }

    private static (string Model, string? Title, bool HasTitleEvent) ReadCopilotCliMetadata(
        IEnumerable<string> lines,
        bool titles)
    {
        var model = "copilot";
        string? title = null;
        var hasTitleEvent = false;
        foreach (var line in lines)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!root.TryGetProperty("type", out var type)
                    || type.ValueKind != JsonValueKind.String
                    || !root.TryGetProperty("data", out var data)
                    || data.ValueKind != JsonValueKind.Object)
                    continue;

                var eventType = type.GetString();
                if (titles && eventType == "session.title_changed")
                {
                    hasTitleEvent = true;
                    title = data.TryGetProperty("title", out var titleValue)
                        && titleValue.ValueKind == JsonValueKind.String
                            ? titleValue.GetString()
                            : null;
                }

                var property = eventType == "session.start" ? "selectedModel"
                    : eventType == "assistant.message" ? "model"
                    : null;
                if (property is not null
                    && TryFindStringProperty(data, property, out var value)
                    && !string.IsNullOrWhiteSpace(value))
                    model = value!;
            }
            catch (JsonException)
            {
                // A partial final line is read again on the next poll.
            }
        }
        return (model, title, hasTitleEvent);
    }

    private string? ReadCopilotCliStoredTitle(string sessionDirectory)
    {
        var metadataPath = Path.Combine(sessionDirectory, "vscode.metadata.json");
        try
        {
            if (File.Exists(metadataPath))
            {
                using var stream = new FileStream(
                    metadataPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                var buffer = new char[CopilotCliWorkspaceMaxChars];
                var count = reader.ReadBlock(buffer, 0, buffer.Length);
                using var document = JsonDocument.Parse(new string(buffer, 0, count));
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && TryFindStringProperty(document.RootElement, "customTitle", out var customTitle)
                    && !string.IsNullOrWhiteSpace(customTitle))
                    return customTitle;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            log.LogDebug("Copilot session title metadata unavailable: {Msg}", ex.Message);
        }

        var workspacePath = Path.Combine(sessionDirectory, "workspace.yaml");
        try
        {
            if (!File.Exists(workspacePath))
                return null;

            using var stream = new FileStream(
                workspacePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var buffer = new char[CopilotCliWorkspaceMaxChars];
            var count = reader.ReadBlock(buffer, 0, buffer.Length);
            var yaml = new string(buffer, 0, count);
            return ReadCopilotCliYamlScalar(yaml, "name");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogDebug("Copilot session workspace title unavailable: {Msg}", ex.Message);
            return null;
        }
    }

    internal static string CopilotCliState(IEnumerable<string> lines, DateTime lastWriteUtc, DateTime nowUtc)
    {
        var open = false;
        var anonymousPermissionPending = false;
        var pendingPermissions = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in lines)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!TryFindStringProperty(root, "type", out var type)
                    || !root.TryGetProperty("data", out var data)
                    || data.ValueKind != JsonValueKind.Object)
                    continue;

                if (type == "assistant.turn_start")
                {
                    open = true;
                }
                else if (type == "assistant.turn_end")
                {
                    open = false;
                }
                else if (type == "permission.requested")
                {
                    if (TryFindStringProperty(data, "requestId", out var requestId) && !string.IsNullOrWhiteSpace(requestId))
                        pendingPermissions.Add(requestId!);
                    else
                        anonymousPermissionPending = true;
                }
                else if (type == "permission.completed")
                {
                    if (TryFindStringProperty(data, "requestId", out var requestId) && !string.IsNullOrWhiteSpace(requestId))
                        pendingPermissions.Remove(requestId!);
                    else
                    {
                        pendingPermissions.Clear();
                        anonymousPermissionPending = false;
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore a line that is still being appended.
            }
        }

        var age = nowUtc - lastWriteUtc;
        if ((anonymousPermissionPending || pendingPermissions.Count > 0) && age < CopilotCliAttentionWindow)
            return "attention";
        return open && age < CopilotCliWorkingWindow ? "working" : "idle";
    }

    private (string ProjectName, string? Cwd) ResolveCopilotCliWorkspace(string sessionDirectory)
    {
        var metadataPath = Path.Combine(sessionDirectory, "workspace.yaml");
        var info = new FileInfo(metadataPath);
        var written = info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue;
        var length = info.Exists ? info.Length : -1;

        if (_copilotCliWorkspaces.TryGetValue(sessionDirectory, out var cached)
            && cached.LastWriteUtc == written && cached.Length == length)
            return (cached.ProjectName, cached.Cwd);

        var project = "Copilot CLI";
        string? cwd = null;
        if (info.Exists)
        {
            try
            {
                using var stream = new FileStream(metadataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                var buffer = new char[CopilotCliWorkspaceMaxChars];
                var count = reader.ReadBlock(buffer, 0, buffer.Length);
                cwd = ReadCopilotCliYamlScalar(new string(buffer, 0, count), "cwd");
                project = CopilotCliProjectName(cwd);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Fall back to the provider label; a later pass retries changed or unreadable metadata.
            }
        }

        _copilotCliWorkspaces[sessionDirectory] = new CopilotCliWorkspaceCache(written, length, project, cwd);
        return (project, cwd);
    }

    internal static string CopilotCliProjectName(string? cwd, string? userHome = null)
    {
        if (string.IsNullOrWhiteSpace(cwd))
            return "Copilot CLI";

        var path = DecodeVsCodeUri(cwd.Trim());
        userHome ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.IsNullOrEmpty(userHome)
            && string.Equals(path.TrimEnd('/', '\\'), userHome.TrimEnd('/', '\\'), comparison))
            return "Copilot CLI";

        var leaf = path.TrimEnd('/', '\\').Split('/', '\\').LastOrDefault();
        if (!string.IsNullOrWhiteSpace(leaf) && leaf.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase))
            leaf = Path.GetFileNameWithoutExtension(leaf);
        return SanitizeCopilotChatProject(string.IsNullOrWhiteSpace(leaf) ? "Copilot CLI" : leaf);
    }

    private static string? ReadCopilotCliYamlScalar(string yaml, string key)
    {
        foreach (var line in yaml.Split('\n'))
        {
            var trimmed = line.TrimStart();
            if (!trimmed.StartsWith(key, StringComparison.Ordinal)
                || trimmed.Length <= key.Length
                || trimmed[key.Length] != ':')
                continue;

            var value = trimmed[(key.Length + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                try { return JsonSerializer.Deserialize<string>(value); }
                catch (JsonException) { return value[1..^1]; }
            }
            if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
                return value[1..^1].Replace("''", "'", StringComparison.Ordinal);
            return value.Length == 0 ? null : value;
        }

        return null;
    }

    private static void DiscoverCopilotChatSessions(
        string userDirectory,
        DateTime cutoffUtc,
        List<(DateTime LastWriteUtc, CopilotChatCandidate Candidate)> candidates)
    {
        var workspaceStorage = Path.Combine(userDirectory, "workspaceStorage");
        try
        {
            if (Directory.Exists(workspaceStorage))
            {
                foreach (var workspaceDir in Directory.EnumerateDirectories(workspaceStorage))
                {
                    var chatDir = Path.Combine(workspaceDir, "chatSessions");
                    if (Directory.Exists(chatDir))
                        AddCopilotChatFiles(chatDir, workspaceDir, emptyWindow: false, cutoffUtc, candidates);
                }
            }

            var emptyWindowDir = Path.Combine(userDirectory, "globalStorage", "emptyWindowChatSessions");
            if (Directory.Exists(emptyWindowDir))
                AddCopilotChatFiles(emptyWindowDir, string.Empty, emptyWindow: true, cutoffUtc, candidates);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A single unavailable VS Code storage directory must not stop other channels from being scanned.
        }
    }

    private static void AddCopilotChatFiles(
        string chatDirectory,
        string workspaceDirectory,
        bool emptyWindow,
        DateTime cutoffUtc,
        List<(DateTime LastWriteUtc, CopilotChatCandidate Candidate)> candidates)
    {
        try
        {
            foreach (var filePath in Directory.EnumerateFiles(chatDirectory, "*.jsonl"))
            {
                var info = new FileInfo(filePath);
                if (!info.Exists || info.Length == 0 || info.LastWriteTimeUtc < cutoffUtc)
                    continue;
                candidates.Add((info.LastWriteTimeUtc, new CopilotChatCandidate(filePath, workspaceDirectory, emptyWindow)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder may disappear between enumeration and stat.
        }
    }

    private AgentSession? ParseCopilotChatJsonl(
        string filePath,
        string sessionId,
        string project,
        DateTime lastWriteUtc,
        DateTime creationUtc,
        bool titles)
    {
        using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        var head = ReadCopilotChatLines(stream, 0, CopilotChatHeadBytes, skipFirstPartialLine: false);
        var tailOffset = Math.Max(0, stream.Length - CopilotChatTailBytes);
        var tail = tailOffset == 0
            ? head
            : ReadCopilotChatLines(stream, tailOffset, CopilotChatTailBytes, skipFirstPartialLine: true);

        var model = "copilot";
        string? title = null;
        foreach (var line in head)
            ReadCopilotChatMetadata(line, ref model, ref title, titles);

        foreach (var line in tail)
            ReadCopilotChatMetadata(line, ref model, ref title, titles);

        var state = CopilotChatState(tail, lastWriteUtc, DateTime.UtcNow);
        var shortId = sessionId.Length > 4 ? sessionId[..4] : sessionId;

        return new AgentSession(
            Id: "copilot-chat:" + sessionId,
            Tool: "copilot-chat",
            Name: $"{project.ToLowerInvariant()}-{shortId}",
            Project: project,
            Status: state switch { "working" => "busy", "attention" => "waiting", _ => "idle" },
            WaitingFor: state == "attention" ? "confirmation" : null,
            Since: new DateTimeOffset(lastWriteUtc).ToUnixTimeMilliseconds(),
            StartedAt: new DateTimeOffset(creationUtc).ToUnixTimeMilliseconds(),
            Model: NormalizeCopilotChatModel(model),
            Title: titles ? CleanTitle(title) : null);
    }

    private static List<string> ReadCopilotChatLines(FileStream stream, long offset, int maxBytes, bool skipFirstPartialLine)
    {
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[(int)Math.Min(maxBytes, stream.Length - offset)];
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
            if (read == 0)
                break;
            totalRead += read;
        }

        var lines = Encoding.UTF8.GetString(buffer, 0, totalRead).Split('\n');
        var result = new List<string>(lines.Length);
        for (var i = skipFirstPartialLine ? 1 : 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (!string.IsNullOrWhiteSpace(line))
                result.Add(line);
        }
        return result;
    }

    private static void ReadCopilotChatMetadata(string line, ref string model, ref string? title, bool titles)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            var hasPatchValue = root.TryGetProperty("v", out var patchValue);
            var value = hasPatchValue ? patchValue : root;
            var keyPath = root.TryGetProperty("k", out var keys) && keys.ValueKind == JsonValueKind.Array
                ? keys.EnumerateArray().Select(key => key.ValueKind == JsonValueKind.String ? key.GetString() : key.ToString()).ToArray()
                : [];

            var initialSnapshot = root.TryGetProperty("kind", out var kind)
                && kind.ValueKind == JsonValueKind.Number && kind.GetInt32() == 0;
            var modelPatch = initialSnapshot || keyPath.Contains("selectedModel", StringComparer.Ordinal)
                || keyPath.Length > 0 && keyPath[^1] == "modelId";
            if ((!hasPatchValue || modelPatch) && TryReadCopilotModel(value, out var foundModel))
                model = foundModel;
            else if (hasPatchValue && keyPath.Length > 1 && keyPath[^2] == "selectedModel"
                && keyPath[^1] == "identifier"
                && patchValue.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(patchValue.GetString()))
                model = patchValue.GetString()!;
            else if (TryFindStringProperty(value, "modelId", out var modelId) && !string.IsNullOrWhiteSpace(modelId))
                model = modelId!;

            if (!titles)
                return;
            if (TryFindStringProperty(value, "customTitle", out var customTitle) && !string.IsNullOrWhiteSpace(customTitle))
                title = customTitle;
            else if (hasPatchValue && keyPath.Length > 0 && keyPath[^1] == "customTitle" && patchValue.ValueKind == JsonValueKind.String)
                title = patchValue.GetString();
        }
        catch (JsonException)
        {
            // A partial final line is read again on the next poll.
        }
    }

    private static bool TryReadCopilotModel(JsonElement value, out string model)
    {
        model = string.Empty;
        if (value.ValueKind != JsonValueKind.Object)
            return false;

        if (TryFindStringProperty(value, "identifier", out var directIdentifier)
            && !string.IsNullOrWhiteSpace(directIdentifier))
        {
            model = directIdentifier!;
            return true;
        }

        if (value.TryGetProperty("inputState", out var inputState)
            && inputState.ValueKind == JsonValueKind.Object
            && inputState.TryGetProperty("selectedModel", out var selectedModel))
        {
            if (selectedModel.ValueKind == JsonValueKind.Object
                && TryFindStringProperty(selectedModel, "identifier", out var identifier)
                && !string.IsNullOrWhiteSpace(identifier))
            {
                model = identifier!;
                return true;
            }
            if (selectedModel.ValueKind == JsonValueKind.String && selectedModel.GetString() is { Length: > 0 } selected)
            {
                model = selected;
                return true;
            }
        }

        if (value.TryGetProperty("selectedModel", out var directModel))
        {
            if (directModel.ValueKind == JsonValueKind.Object
                && TryFindStringProperty(directModel, "identifier", out var identifier)
                && !string.IsNullOrWhiteSpace(identifier))
            {
                model = identifier!;
                return true;
            }
            if (directModel.ValueKind == JsonValueKind.String && directModel.GetString() is { Length: > 0 } selected)
            {
                model = selected;
                return true;
            }
        }

        return false;
    }

    private static CopilotChatTurn ParseCopilotChatTurn(IEnumerable<string> lines)
    {
        var turn = new CopilotChatTurn(false, false);
        var lastRequestIndex = -1;

        foreach (var line in lines)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    continue;

                var kind = root.TryGetProperty("kind", out var kindValue) && kindValue.ValueKind == JsonValueKind.Number
                    ? kindValue.GetInt32()
                    : -1;
                if (kind == 0 && root.TryGetProperty("v", out var initialState))
                {
                    turn = ReadCopilotChatSnapshot(initialState, out lastRequestIndex);
                    continue;
                }

                if (!root.TryGetProperty("k", out var path) || path.ValueKind != JsonValueKind.Array
                    || !root.TryGetProperty("v", out var value))
                    continue;

                var keys = path.EnumerateArray().ToArray();
                if (keys.Length == 0)
                    continue;

                var first = keys[0].ValueKind == JsonValueKind.String ? keys[0].GetString() : null;
                if (first == "pendingRequests")
                {
                    var pending = keys.Length == 1
                        ? value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0
                        : value.ValueKind is not JsonValueKind.Null and not JsonValueKind.False;
                    turn = turn with { PendingConfirmation = pending };
                    continue;
                }

                if (first != "requests")
                    continue;

                if (keys.Length == 1 && value.ValueKind == JsonValueKind.Array)
                {
                    turn = ReadCopilotChatRequests(value, turn.PendingConfirmation, out lastRequestIndex);
                    continue;
                }

                if (keys.Length < 2 || keys[1].ValueKind != JsonValueKind.Number || !keys[1].TryGetInt32(out var requestIndex))
                    continue;

                if (keys.Length == 2)
                {
                    if (requestIndex >= lastRequestIndex)
                    {
                        lastRequestIndex = requestIndex;
                        turn = ReadCopilotChatRequest(value);
                    }
                    continue;
                }

                if (requestIndex != lastRequestIndex)
                    continue;

                var field = keys[^1].ValueKind == JsonValueKind.String ? keys[^1].GetString() : null;
                if ((field == "result" && value.ValueKind != JsonValueKind.Null)
                    || (field == "completedAt" && value.ValueKind != JsonValueKind.Null)
                    || (field == "isCanceled" && value.ValueKind == JsonValueKind.True))
                    turn = new CopilotChatTurn(false, false);
                else if (field == "pendingRequests")
                    turn = turn with { PendingConfirmation = value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0 };
                else if (field == "response" && CopilotChatHasPendingConfirmation(value))
                    turn = turn with { PendingConfirmation = true };
            }
            catch (JsonException)
            {
                // Ignore a line that VS Code is still appending.
            }
        }

        return turn;
    }

    internal static string CopilotChatState(IEnumerable<string> lines, DateTime lastWriteUtc, DateTime nowUtc)
    {
        var turn = ParseCopilotChatTurn(lines);
        var age = nowUtc - lastWriteUtc;
        if (turn.PendingConfirmation && age < CopilotChatAttentionWindow)
            return "attention";
        return turn.Open && age < CopilotChatWorkingWindow ? "working" : "idle";
    }

    private static CopilotChatTurn ReadCopilotChatSnapshot(JsonElement snapshot, out int lastRequestIndex)
    {
        lastRequestIndex = -1;
        if (snapshot.ValueKind != JsonValueKind.Object)
            return new CopilotChatTurn(false, false);

        var pending = snapshot.TryGetProperty("pendingRequests", out var pendingRequests)
            && pendingRequests.ValueKind == JsonValueKind.Array && pendingRequests.GetArrayLength() > 0;
        var turn = snapshot.TryGetProperty("requests", out var requests) && requests.ValueKind == JsonValueKind.Array
            ? ReadCopilotChatRequests(requests, pending, out lastRequestIndex)
            : new CopilotChatTurn(false, pending);
        return turn with { PendingConfirmation = turn.PendingConfirmation || pending };
    }

    private static CopilotChatTurn ReadCopilotChatRequests(JsonElement requests, bool pending, out int lastRequestIndex)
    {
        lastRequestIndex = -1;
        var lastRequest = default(JsonElement);
        foreach (var request in requests.EnumerateArray())
        {
            lastRequest = request;
            lastRequestIndex++;
        }
        return lastRequestIndex < 0
            ? new CopilotChatTurn(false, pending)
            : ReadCopilotChatRequest(lastRequest) with { PendingConfirmation = pending };
    }

    private static CopilotChatTurn ReadCopilotChatRequest(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object)
            return new CopilotChatTurn(true, false);

        var completed = (request.TryGetProperty("result", out var result) && result.ValueKind != JsonValueKind.Null)
            || (request.TryGetProperty("completedAt", out var completedAt) && completedAt.ValueKind != JsonValueKind.Null)
            || (request.TryGetProperty("isCanceled", out var canceled) && canceled.ValueKind == JsonValueKind.True);
        var pending = request.TryGetProperty("pendingRequests", out var pendingRequests)
            && pendingRequests.ValueKind == JsonValueKind.Array && pendingRequests.GetArrayLength() > 0;
        if (!pending && request.TryGetProperty("response", out var response))
            pending = CopilotChatHasPendingConfirmation(response);

        return new CopilotChatTurn(!completed, pending);
    }

    private static bool CopilotChatHasPendingConfirmation(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                if (CopilotChatHasPendingConfirmation(item))
                    return true;
            return false;
        }

        if (element.ValueKind != JsonValueKind.Object)
            return false;

        if (element.TryGetProperty("pendingRequests", out var requests)
            && requests.ValueKind == JsonValueKind.Array && requests.GetArrayLength() > 0)
            return true;

        if (element.TryGetProperty("isComplete", out var complete) && complete.ValueKind == JsonValueKind.False
            && element.TryGetProperty("isConfirmed", out _))
            return true;

        foreach (var name in new[] { "confirmation", "state" })
        {
            if (element.TryGetProperty(name, out var state) && state.ValueKind == JsonValueKind.String
                && state.GetString() is "waitingForConfirmation" or "needsConfirmation")
                return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Name is "response" or "content" or "value"
                && CopilotChatHasPendingConfirmation(property.Value))
                return true;
        }
        return false;
    }

    private string ResolveCopilotChatWorkspace(string workspaceDirectory)
    {
        var hash = Path.GetFileName(workspaceDirectory);
        var metadataPath = Path.Combine(workspaceDirectory, "workspace.json");
        var info = new FileInfo(metadataPath);
        var written = info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue;
        var length = info.Exists ? info.Length : -1;

        if (_copilotChatWorkspaces.TryGetValue(hash, out var cached)
            && cached.LastWriteUtc == written && cached.Length == length)
            return cached.ProjectName;

        var project = hash[..Math.Min(8, hash.Length)];
        if (info.Exists)
        {
            try
            {
                using var stream = new FileStream(metadataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var document = JsonDocument.Parse(stream);
                var root = document.RootElement;
                var rawUri = TryFindStringProperty(root, "folder", out var folder) ? folder
                    : TryFindStringProperty(root, "workspace", out var workspace) ? workspace
                    : null;
                if (!string.IsNullOrWhiteSpace(rawUri))
                {
                    var path = DecodeVsCodeUri(rawUri!);
                    var leaf = path.TrimEnd('/', '\\').Replace('\\', '/').Split('/').LastOrDefault();
                    if (!string.IsNullOrWhiteSpace(leaf))
                        project = leaf.EndsWith(".code-workspace", StringComparison.OrdinalIgnoreCase)
                            ? Path.GetFileNameWithoutExtension(leaf)
                            : leaf;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Fall back to the workspace hash; a later pass retries changed or unreadable metadata.
            }
        }

        project = SanitizeCopilotChatProject(project);
        _copilotChatWorkspaces[hash] = new CopilotChatWorkspaceCache(written, length, project);
        return project;
    }

    internal static string DecodeVsCodeUri(string rawUri)
    {
        const string remoteScheme = "vscode-remote://";
        if (rawUri.StartsWith(remoteScheme, StringComparison.OrdinalIgnoreCase))
        {
            var pathStart = rawUri.IndexOf('/', remoteScheme.Length);
            return pathStart < 0 ? string.Empty : Uri.UnescapeDataString(rawUri[pathStart..]);
        }

        if (Uri.TryCreate(rawUri, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            if (path.Length >= 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':')
                path = path[1..];
            return path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':'
                ? OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path
                : path;
        }

        return Uri.UnescapeDataString(rawUri);
    }

    private static string SanitizeCopilotChatProject(string project)
    {
        var clean = new string(project.Where(character => !char.IsControl(character)).ToArray()).Trim();
        if (clean.Length > 100)
            clean = clean[..100];
        return clean.Length == 0 ? "VS Code" : clean;
    }

    private static string NormalizeCopilotChatModel(string model)
    {
        const string prefix = "copilot/";
        return model.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? model[prefix.Length..] : model;
    }

    private static bool TryFindStringProperty(JsonElement element, string propertyName, out string? value)
    {
        value = null;
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.String)
        {
            value = property.GetString();
            return true;
        }
        return false;
    }

    private static IEnumerable<string> GetVsCodeUserDirectories()
    {
        var channels = new[] { "Code", "Code - Insiders", "VSCodium" };
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrEmpty(appData))
                foreach (var channel in channels)
                    yield return Path.Combine(appData, channel, "User");
        }
        else if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
                foreach (var channel in channels)
                    yield return Path.Combine(home, "Library", "Application Support", channel, "User");
        }
        else
        {
            var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(configHome))
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                configHome = string.IsNullOrEmpty(home) ? string.Empty : Path.Combine(home, ".config");
            }
            if (!string.IsNullOrEmpty(configHome))
                foreach (var channel in channels)
                    yield return Path.Combine(configHome, channel, "User");
        }
    }
}
