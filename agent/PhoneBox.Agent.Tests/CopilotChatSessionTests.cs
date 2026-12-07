using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

public sealed class CopilotChatSessionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pb-copilot-chat-" + Guid.NewGuid());

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("file:///C%3A/Users/Thomas/My%20Project", @"C:\Users\Thomas\My Project")]
    [InlineData("file:///Users/thomas/My%20Project", "/Users/thomas/My Project")]
    [InlineData("vscode-remote://wsl%2BUbuntu/home/thomas/My%20Project", "/home/thomas/My Project")]
    public void DecodesWorkspaceUris(string uri, string expected)
    {
        Assert.Equal(expected, SessionMonitor.DecodeVsCodeUri(uri));
    }

    [Theory]
    [InlineData("{\"kind\":1,\"k\":[\"requests\",0],\"v\":{\"requestId\":\"r\",\"response\":[]}}", "working")]
    [InlineData("{\"kind\":1,\"k\":[\"pendingRequests\"],\"v\":[{\"id\":\"confirmation\"}]}", "attention")]
    [InlineData("{\"kind\":2,\"k\":[\"requests\"],\"v\":[{\"requestId\":\"r\",\"result\":{\"metadata\":{}}}]}", "idle")]
    [InlineData("{\"kind\":1,\"k\":[\"requests\",0,\"isCanceled\"],\"v\":true}", "idle")]
    public void ParsesJsonlTurnState(string record, string expected)
    {
        var state = SessionMonitor.CopilotChatState(
            [Header, record],
            DateTime.UtcNow,
            DateTime.UtcNow);

        Assert.Equal(expected, state);
    }

    [Fact]
    public void ReadsWorkspaceNameModelAndSessionWithoutConversationContent()
    {
        var userDirectory = Path.Combine(_root, "User");
        var workspaceDirectory = Path.Combine(userDirectory, "workspaceStorage", "0123456789abcdef");
        var chatDirectory = Path.Combine(workspaceDirectory, "chatSessions");
        Directory.CreateDirectory(chatDirectory);
        File.WriteAllText(Path.Combine(workspaceDirectory, "workspace.json"),
            "{\"folder\":\"file:///C%3A/Users/Thomas/PhoneBox%20Project\"}");

        var file = Path.Combine(chatDirectory, "session-1234.jsonl");
        File.WriteAllText(file, Header + "\n"
            + "{\"kind\":1,\"k\":[\"customTitle\"],\"v\":\"Private prompt-derived title\"}\n"
            + "{\"kind\":1,\"k\":[\"requests\",0],\"v\":{\"requestId\":\"r\",\"prompt\":\"SECRET PROMPT\",\"response\":[]}}\n");

        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        var session = Assert.Single(monitor.ReadCopilotChat(userDirectory, titles: false));

        Assert.Equal("copilot-chat:session-1234", session.Id);
        Assert.Equal("copilot-chat", session.Tool);
        Assert.Equal("PhoneBox Project", session.Project);
        Assert.Equal("phonebox project-sess", session.Name);
        Assert.Equal("busy", session.Status);
        Assert.Equal("gpt-4.1", session.Model);
        Assert.Null(session.Title);
        Assert.DoesNotContain("SECRET PROMPT", JsonSerializer.Serialize(session));
    }

    [Fact]
    public void SharesCustomTitleOnlyWhenEnabled()
    {
        var userDirectory = Path.Combine(_root, "User");
        var workspaceDirectory = Path.Combine(userDirectory, "workspaceStorage", "0123456789abcdef");
        var chatDirectory = Path.Combine(workspaceDirectory, "chatSessions");
        Directory.CreateDirectory(chatDirectory);
        File.WriteAllText(Path.Combine(workspaceDirectory, "workspace.json"), "{\"folder\":\"file:///C%3A/work/project\"}");
        File.WriteAllText(Path.Combine(chatDirectory, "session-5678.jsonl"),
            Header + "\n{\"kind\":1,\"k\":[\"customTitle\"],\"v\":\"Local title\"}\n");

        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        var session = Assert.Single(monitor.ReadCopilotChat(userDirectory, titles: true));

        Assert.Equal("Local title", session.Title);
    }

    [Theory]
    [InlineData(@"C:\Users\Thomas\My Project", "My Project")]
    [InlineData("/home/thomas/My Project", "My Project")]
    [InlineData("vscode-remote://wsl%2BUbuntu/home/thomas/My%20Project", "My Project")]
    public void GetsCopilotCliProjectFromWorkspacePath(string cwd, string expected)
    {
        Assert.Equal(expected, SessionMonitor.CopilotCliProjectName(cwd));
    }

    [Fact]
    public void DoesNotUseUserHomeNameAsProject()
    {
        Assert.Equal("Copilot CLI", SessionMonitor.CopilotCliProjectName(_root, _root));
    }

    [Theory]
    [InlineData("{\"type\":\"assistant.turn_start\",\"data\":{\"turnId\":\"t1\"}}", "working")]
    [InlineData("{\"type\":\"permission.requested\",\"data\":{\"requestId\":\"p1\"}}", "attention")]
    [InlineData("{\"type\":\"permission.requested\",\"data\":{\"requestId\":\"p1\"}}\n{\"type\":\"permission.completed\",\"data\":{\"requestId\":\"p1\"}}", "idle")]
    [InlineData("{\"type\":\"assistant.turn_start\",\"data\":{\"turnId\":\"t1\"}}\n{\"type\":\"assistant.turn_end\",\"data\":{\"turnId\":\"t1\"}}", "idle")]
    public void ParsesCopilotCliTurnAndPermissionState(string records, string expected)
    {
        var state = SessionMonitor.CopilotCliState(
            records.Split('\n'),
            DateTime.UtcNow,
            DateTime.UtcNow);

        Assert.Equal(expected, state);
    }

    [Fact]
    public void ReadsCopilotCliWorkspaceAndModelWithoutConversationContent()
    {
        var copilotHome = Path.Combine(_root, "copilot-home");
        var sessionDirectory = Path.Combine(copilotHome, "session-state", "session-1234");
        Directory.CreateDirectory(sessionDirectory);
        File.WriteAllText(Path.Combine(sessionDirectory, "workspace.yaml"),
            $@"cwd: 'C:\Users\Thomas\PhoneBox Project'{Environment.NewLine}");

        var eventsPath = Path.Combine(sessionDirectory, "events.jsonl");
        File.WriteAllText(eventsPath, string.Join(Environment.NewLine,
        [
            "{\"type\":\"session.start\",\"data\":{\"selectedModel\":\"auto\"}}",
            "{\"type\":\"user.message\",\"data\":{\"content\":\"SECRET PROMPT\"}}",
            "{\"type\":\"assistant.turn_start\",\"data\":{\"turnId\":\"t1\"}}",
            "{\"type\":\"assistant.message\",\"data\":{\"model\":\"copilot/gpt-4.1\",\"content\":\"SECRET RESPONSE\"}}",
        ]));

        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        var session = Assert.Single(monitor.ReadCopilotCli(copilotHome));

        Assert.Equal("copilot-cli:session-1234", session.Id);
        Assert.Equal("copilot-cli", session.Tool);
        Assert.Equal("PhoneBox Project", session.Project);
        Assert.Equal("phonebox project-sess", session.Name);
        Assert.Equal("busy", session.Status);
        Assert.Equal("gpt-4.1", session.Model);
        Assert.Null(session.Title);
        var serialized = JsonSerializer.Serialize(session);
        Assert.DoesNotContain("SECRET PROMPT", serialized);
        Assert.DoesNotContain("SECRET RESPONSE", serialized);
    }

    [Fact]
    public void SharesCopilotCliTitleEventsOnlyWhenEnabled()
    {
        var copilotHome = Path.Combine(_root, "copilot-home");
        var sessionDirectory = Path.Combine(copilotHome, "session-state", "session-title");
        Directory.CreateDirectory(sessionDirectory);
        File.WriteAllText(Path.Combine(sessionDirectory, "workspace.yaml"),
            $@"cwd: '/work/phonebox'{Environment.NewLine}user_named: false{Environment.NewLine}name: 'Not a custom title'{Environment.NewLine}");
        File.WriteAllText(Path.Combine(sessionDirectory, "events.jsonl"), string.Join(Environment.NewLine,
        [
            "{\"type\":\"session.start\",\"data\":{\"selectedModel\":\"auto\"}}",
            "{\"type\":\"session.title_changed\",\"data\":{\"title\":\"A private title\"}}",
            "{\"type\":\"assistant.turn_end\",\"data\":{\"turnId\":\"t1\"}}",
        ]));

        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        var withTitles = Assert.Single(monitor.ReadCopilotCli(copilotHome, titles: true));
        var withoutTitles = Assert.Single(monitor.ReadCopilotCli(copilotHome));

        Assert.Equal("A private title", withTitles.Title);
        Assert.Null(withoutTitles.Title);
        Assert.DoesNotContain("A private title", JsonSerializer.Serialize(withoutTitles));
    }

    [Fact]
    public void ReadsCopilotCliSidecarTitleOnlyWhenEnabled()
    {
        var copilotHome = Path.Combine(_root, "copilot-home");
        var sessionDirectory = Path.Combine(copilotHome, "session-state", "session-with-name");
        Directory.CreateDirectory(sessionDirectory);
        File.WriteAllText(Path.Combine(sessionDirectory, "workspace.yaml"),
            $@"cwd: '/work/phonebox'{Environment.NewLine}user_named: false{Environment.NewLine}name: 'Not a custom title'{Environment.NewLine}");
        File.WriteAllText(Path.Combine(sessionDirectory, "vscode.metadata.json"),
            "{\"origin\":\"vscode\",\"customTitle\":\"Renamed session\"}");
        File.WriteAllText(Path.Combine(sessionDirectory, "events.jsonl"),
            "{\"type\":\"session.start\",\"data\":{\"selectedModel\":\"auto\"}}");

        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        var session = Assert.Single(monitor.ReadCopilotCli(copilotHome, titles: true));
        var withoutTitles = Assert.Single(monitor.ReadCopilotCli(copilotHome));

        Assert.Equal("Renamed session", session.Title);
        Assert.Null(withoutTitles.Title);
    }

    [Fact]
    public void ReadsCopilotCliWorkspaceSessionName()
    {
        var copilotHome = Path.Combine(_root, "copilot-home");
        var sessionDirectory = Path.Combine(copilotHome, "session-state", "session-with-name");
        Directory.CreateDirectory(sessionDirectory);
        File.WriteAllText(Path.Combine(sessionDirectory, "workspace.yaml"),
            $@"cwd: '/work/phonebox'{Environment.NewLine}user_named: false{Environment.NewLine}name: 'Generated session title'{Environment.NewLine}");
        File.WriteAllText(Path.Combine(sessionDirectory, "events.jsonl"),
            "{\"type\":\"session.start\",\"data\":{\"selectedModel\":\"auto\"}}");

        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        var session = Assert.Single(monitor.ReadCopilotCli(copilotHome, titles: true));

        Assert.Equal("Generated session title", session.Title);
    }

    [Fact]
    public void PrefersVSCodeCachedCopilotTitleWhenTitleSharingIsEnabled()
    {
        var copilotHome = Path.Combine(_root, "copilot-home");
        var sessionDirectory = Path.Combine(copilotHome, "session-state", "session-cache");
        var workspacePath = Path.Combine(_root, "PhoneBox");
        var userDirectory = Path.Combine(_root, "vscode", "User");
        var workspaceDirectory = Path.Combine(userDirectory, "workspaceStorage", "workspace-hash");
        Directory.CreateDirectory(sessionDirectory);
        Directory.CreateDirectory(workspacePath);
        Directory.CreateDirectory(workspaceDirectory);
        File.WriteAllText(Path.Combine(sessionDirectory, "workspace.yaml"),
            $"cwd: '{workspacePath.Replace('\\', '/')}'{Environment.NewLine}");
        File.WriteAllText(Path.Combine(workspaceDirectory, "workspace.json"),
            JsonSerializer.Serialize(new { folder = new Uri(workspacePath).AbsoluteUri }));

        var eventsPath = Path.Combine(sessionDirectory, "events.jsonl");
        File.WriteAllText(eventsPath, string.Join(Environment.NewLine,
        [
            "{\"type\":\"session.start\",\"data\":{\"selectedModel\":\"auto\"}}",
            "{\"type\":\"session.title_changed\",\"data\":{\"title\":\"Prompt-derived event title\"}}",
        ]));
        var eventInfo = new FileInfo(eventsPath);
        var cachedTitle = "Cached VS Code title";
        var sessionIndex = JsonSerializer.Serialize(new
        {
            entries = new[]
            {
                new
                {
                    sessionId = "agent-host-copilotcli:/cached-session",
                    title = cachedTitle,
                    lastMessageDate = new DateTimeOffset(eventInfo.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                    timing = new
                    {
                        created = new DateTimeOffset(eventInfo.CreationTimeUtc).ToUnixTimeMilliseconds(),
                    },
                },
            },
        });
        var databasePath = Path.Combine(workspaceDirectory, "state.vscdb");
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString();
        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE ItemTable (key TEXT PRIMARY KEY, value BLOB)";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO ItemTable (key, value) VALUES ($key, $value)";
            command.Parameters.AddWithValue("$key", "chat.ChatSessionStore.index");
            command.Parameters.AddWithValue("$value", sessionIndex);
            command.ExecuteNonQuery();
        }

        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        var session = Assert.Single(monitor.ReadCopilotCli(copilotHome, titles: true, vscodeUserDirectory: userDirectory));
        var withoutTitles = Assert.Single(monitor.ReadCopilotCli(copilotHome, vscodeUserDirectory: userDirectory));

        Assert.Equal(cachedTitle, session.Title);
        Assert.Null(withoutTitles.Title);
    }

    [Fact]
    public void CopilotHomeUsesOverrideOrUserHomeDefault()
    {
        Assert.Equal(Path.Combine(_root, ".copilot"),
            SessionMonitor.ResolveCopilotHome(null, _root));
        Assert.Equal(Path.Combine(_root, "custom-copilot-home"),
            SessionMonitor.ResolveCopilotHome(Path.Combine(_root, "custom-copilot-home"), _root));
    }

    [Fact]
    public void SkipsCopilotCliSessionsOlderThanThreeHours()
    {
        var copilotHome = Path.Combine(_root, "copilot-home");
        var sessionDirectory = Path.Combine(copilotHome, "session-state", "old-session");
        Directory.CreateDirectory(sessionDirectory);
        var eventsPath = Path.Combine(sessionDirectory, "events.jsonl");
        File.WriteAllText(eventsPath, "{\"type\":\"assistant.turn_start\",\"data\":{\"turnId\":\"t1\"}}");
        File.SetLastWriteTimeUtc(eventsPath, DateTime.UtcNow.AddHours(-4));

        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance);

        Assert.Empty(monitor.ReadCopilotCli(copilotHome));
    }

    private const string Header =
        "{\"kind\":0,\"v\":{\"sessionId\":\"session-1234\",\"inputState\":{\"selectedModel\":{\"identifier\":\"copilot/gpt-4.1\"}},\"requests\":[],\"pendingRequests\":[]}}";
}
