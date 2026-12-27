using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Moko.Domain;

namespace Moko.Infrastructure;

public sealed class SqliteMokoStore : IMokoStore
{
    private readonly string _connectionString;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public SqliteMokoStore(string databasePath)
    {
        if (!Path.IsPathFullyQualified(databasePath)) databasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = true }.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = Schema;
        command.ExecuteNonQuery();
        MigrateLegacyDraftTablesIfNeeded(connection);
        EnsureColumn(connection, "creative_sessions", "archived", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "creative_sessions", "title_customized", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "publish_confirmations", "batch_id", "TEXT");
        EnsureColumn(connection, "publish_tasks", "batch_id", "TEXT");
        EnsureColumn(connection, "publish_tasks", "batch_ordinal", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "publish_tasks", "published_url", "TEXT");
        EnsureColumn(connection, "platform_drafts", "platform_options_json", "TEXT");
        EnsureColumn(connection, "publish_tasks", "platform_status", "TEXT");
        using (var batchIndex = connection.CreateCommand())
        {
            batchIndex.CommandText = """
                CREATE TABLE IF NOT EXISTS publish_batches(
                    id TEXT PRIMARY KEY,creation_id TEXT NOT NULL,status TEXT NOT NULL,total_count INTEGER NOT NULL,
                    succeeded_count INTEGER NOT NULL,created_at TEXT NOT NULL,started_at TEXT,finished_at TEXT);
                CREATE INDEX IF NOT EXISTS idx_publish_tasks_batch ON publish_tasks(batch_id,batch_ordinal);
                CREATE INDEX IF NOT EXISTS idx_confirmations_batch ON publish_confirmations(batch_id);
                CREATE TABLE IF NOT EXISTS note_metrics_snapshots(
                    id TEXT PRIMARY KEY,platform_id TEXT NOT NULL,note_id TEXT NOT NULL,account_id TEXT,
                    draft_id TEXT,creation_id TEXT,captured_at TEXT NOT NULL,
                    impressions REAL,views REAL,likes REAL,collects REAL,comments REAL,shares REAL,follows REAL,completion_rate REAL);
                CREATE INDEX IF NOT EXISTS idx_note_metrics_lookup ON note_metrics_snapshots(platform_id,note_id,captured_at);
                CREATE TABLE IF NOT EXISTS note_comment_snapshots(
                    id TEXT PRIMARY KEY,platform_id TEXT NOT NULL,note_id TEXT NOT NULL,account_id TEXT,captured_at TEXT NOT NULL,payload_json TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS idx_note_comments_note ON note_comment_snapshots(platform_id,note_id,captured_at);
                CREATE TABLE IF NOT EXISTS public_note_snapshots(
                    id TEXT PRIMARY KEY,platform_id TEXT NOT NULL,note_id TEXT NOT NULL,account_id TEXT,captured_at TEXT NOT NULL,payload_json TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS idx_public_note_snapshots_note ON public_note_snapshots(platform_id,note_id,captured_at);
                CREATE TABLE IF NOT EXISTS public_note_comment_snapshots(
                    id TEXT PRIMARY KEY,platform_id TEXT NOT NULL,note_id TEXT NOT NULL,account_id TEXT,captured_at TEXT NOT NULL,payload_json TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS idx_public_note_comments_note ON public_note_comment_snapshots(platform_id,note_id,captured_at);
                CREATE TABLE IF NOT EXISTS public_interaction_audits(
                    id TEXT PRIMARY KEY,kind TEXT NOT NULL,note_id TEXT NOT NULL,comment_id TEXT,account_id TEXT,
                    tab_id INTEGER,confirmation_mode TEXT NOT NULL,result_status TEXT NOT NULL,
                    before_state TEXT,after_state TEXT,executed_at TEXT NOT NULL,ticket_id TEXT);
                CREATE INDEX IF NOT EXISTS idx_public_interaction_audit_time ON public_interaction_audits(kind,executed_at);
                CREATE TABLE IF NOT EXISTS action_tickets(
                    token TEXT PRIMARY KEY,kind TEXT NOT NULL,payload_json TEXT NOT NULL,expires_at TEXT NOT NULL,consumed INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE IF NOT EXISTS platform_account_profiles(
                    platform_id TEXT NOT NULL,account_id TEXT NOT NULL,red_id TEXT NOT NULL,display_name TEXT NOT NULL,
                    remark TEXT,default_options_json TEXT,created_at TEXT NOT NULL,updated_at TEXT NOT NULL,
                    PRIMARY KEY(platform_id,account_id));
                """;
            batchIndex.ExecuteNonQuery();
        }
        EnsureColumn(connection, "note_metrics_snapshots", "title", "TEXT");
    }

    public static string DefaultDatabasePath()
    {
        if (Environment.GetEnvironmentVariable("MOKO_DATABASE_PATH") is { Length: > 0 } overridePath) return Path.GetFullPath(overridePath);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "Library", "Application Support", "com.moko.app", "avalonia", "moko.sqlite3");
    }

    public IReadOnlyList<CreativeSessionSummary> ListSessions() => QuerySessions("s.archived = 0");

    public IReadOnlyList<CreativeSessionSummary> ListArchivedSessions() => QuerySessions("s.archived = 1");

    private IReadOnlyList<CreativeSessionSummary> QuerySessions(string predicate)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT s.id, s.title, s.updated_at, d.id, d.status,
                   COALESCE((SELECT m.content FROM messages m WHERE m.session_id = s.id AND m.role = 'user' ORDER BY m.sequence LIMIT 1), NULLIF(d.body, '')),
                   s.archived,
                   d.platform_id
            FROM creative_sessions s
            LEFT JOIN creations c ON c.id = (SELECT c2.id FROM creations c2 WHERE c2.session_id = s.id ORDER BY c2.updated_at DESC, c2.rowid DESC LIMIT 1)
            LEFT JOIN platform_drafts d ON d.id = COALESCE((SELECT d1.id FROM platform_drafts d1 WHERE d1.id = c.primary_draft_id AND d1.creation_id = c.id), (SELECT d3.id FROM platform_drafts d3 WHERE d3.creation_id = c.id ORDER BY d3.created_at, d3.rowid LIMIT 1))
            WHERE {predicate}
            ORDER BY s.updated_at DESC, s.id DESC;
            """;
        var raw = new List<(CreativeSessionSummary Summary, Guid? CreationId)>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var preview = reader.IsDBNull(5) ? null : CleanPreview(reader.GetString(5));
                var draftId = reader.IsDBNull(3) ? (Guid?)null : ReadGuid(reader, 3);
                raw.Add((new CreativeSessionSummary(
                    ReadGuid(reader, 0), reader.GetString(1), Date(reader, 2),
                    draftId,
                    reader.IsDBNull(4) ? null : Enum.Parse<DraftStatus>(reader.GetString(4), true),
                    preview, reader.GetInt32(6) != 0,
                    reader.IsDBNull(7) ? null : reader.GetString(7)), null));
            }
        }
        var result = new List<CreativeSessionSummary>(raw.Count);
        foreach (var (summary, _) in raw)
        {
            result.Add(summary with { AggregateKind = ComputeSessionAggregateKind(connection, summary.Id, out var aggregateStatus), DraftStatus = aggregateStatus ?? summary.DraftStatus });
        }
        return result;
    }

    public void RenameSession(Guid sessionId, string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE creative_sessions SET title=$title, title_customized=1 WHERE id=$id;";
        command.Parameters.AddWithValue("$title", title.Trim());
        command.Parameters.AddWithValue("$id", sessionId.ToString());
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("对话不存在");
    }

    public void SetSessionArchived(Guid sessionId, bool archived)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE creative_sessions SET archived=$archived WHERE id=$id;";
        command.Parameters.AddWithValue("$archived", archived ? 1 : 0);
        command.Parameters.AddWithValue("$id", sessionId.ToString());
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("对话不存在");
    }

    public void DeleteSession(Guid sessionId)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        using (var check = connection.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT COUNT(*) FROM creative_sessions WHERE id=$id;";
            check.Parameters.AddWithValue("$id", sessionId.ToString());
            if (Convert.ToInt32(check.ExecuteScalar()) == 0) throw new InvalidOperationException("对话不存在");
        }
        const string draftIds = "SELECT d.id FROM platform_drafts d JOIN creations c ON c.id=d.creation_id WHERE c.session_id=$id";
        using (var guard = connection.CreateCommand())
        {
            guard.Transaction = tx;
            guard.CommandText = $"SELECT COUNT(*) FROM publish_tasks WHERE draft_id IN ({draftIds}) AND lower(status) IN ('queued','running');";
            guard.Parameters.AddWithValue("$id", sessionId.ToString());
            if (Convert.ToInt32(guard.ExecuteScalar()) > 0)
                throw new InvalidOperationException("该作品有正在排队或执行中的发布任务，请先取消或等待完成后再删除");
        }
        foreach (var sql in new[]
        {
            $"DELETE FROM publish_tasks WHERE draft_id IN ({draftIds});",
            $"DELETE FROM publish_confirmations WHERE draft_id IN ({draftIds});",
            "DELETE FROM publish_batches WHERE creation_id IN (SELECT id FROM creations WHERE session_id=$id);",
            "DELETE FROM creative_sessions WHERE id=$id;"
        })
        {
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", sessionId.ToString());
            command.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static string? ComputeSessionAggregateKind(SqliteConnection connection, Guid sessionId, out DraftStatus? aggregateStatus)
    {
        aggregateStatus = null;
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.status FROM platform_drafts d
            WHERE d.creation_id = (SELECT c.id FROM creations c WHERE c.session_id=$session ORDER BY c.updated_at DESC, c.rowid DESC LIMIT 1);
            """;
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        var statuses = new List<DraftStatus>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) statuses.Add(Enum.Parse<DraftStatus>(reader.GetString(0), true));
        }
        if (statuses.Count == 0) return null;
        if (statuses.All(s => s == DraftStatus.Submitted)) { aggregateStatus = DraftStatus.Submitted; return "已提交"; }
        if (statuses.Any(s => s == DraftStatus.Publishing)) { aggregateStatus = DraftStatus.Publishing; return "发布中"; }
        if (statuses.Any(s => s == DraftStatus.NeedsHuman)) { aggregateStatus = DraftStatus.NeedsHuman; return "待核对"; }
        aggregateStatus = DraftStatus.Draft;
        return statuses.Any(s => s == DraftStatus.Submitted) ? "部分已发" : "草稿";
    }

    private static string? CleanPreview(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var singleLine = string.Join(" ", raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return singleLine.Length > 60 ? singleLine[..60] + "…" : singleLine;
    }

    private static void EnsureColumn(SqliteConnection connection, string table, string column, string definition)
    {
        using (var check = connection.CreateCommand())
        {
            check.CommandText = $"PRAGMA table_info({table});";
            using var reader = check.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return;
            }
        }
        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
    }

    public CreativeSession? GetSession(Guid sessionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, title, created_at, updated_at FROM creative_sessions WHERE id=$id;";
        command.Parameters.AddWithValue("$id", sessionId.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? new CreativeSession(ReadGuid(reader, 0), reader.GetString(1), Date(reader, 2), Date(reader, 3)) : null;
    }

    public CreativeSession CreateSession(string title)
    {
        var session = new CreativeSession(Guid.NewGuid(), string.IsNullOrWhiteSpace(title) ? "未命名对话" : title.Trim(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO creative_sessions(id,title,created_at,updated_at) VALUES($id,$title,$created,$updated);";
        command.Parameters.AddWithValue("$id", session.Id.ToString());
        command.Parameters.AddWithValue("$title", session.Title);
        command.Parameters.AddWithValue("$created", Text(session.CreatedAt));
        command.Parameters.AddWithValue("$updated", Text(session.UpdatedAt));
        command.ExecuteNonQuery();
        return session;
    }

    public ChatMessage AppendMessage(Guid sessionId, ChatRole role, string content, string contentJson, MessageStatus status)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (GetSession(connection, transaction, sessionId) is null) throw new InvalidOperationException("对话不存在");
        var message = new ChatMessage(Guid.NewGuid(), sessionId, NextSequence(connection, transaction, sessionId), role, content, contentJson, status, DateTimeOffset.UtcNow);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO messages(id,session_id,sequence,role,content,content_json,status,created_at)
            VALUES($id,$session,$sequence,$role,$content,$json,$status,$created);
            UPDATE creative_sessions SET updated_at=$created WHERE id=$session;
            """;
        command.Parameters.AddWithValue("$id", message.Id.ToString());
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        command.Parameters.AddWithValue("$sequence", message.Sequence);
        command.Parameters.AddWithValue("$role", role.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$json", contentJson);
        command.Parameters.AddWithValue("$status", status.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$created", Text(message.CreatedAt));
        command.ExecuteNonQuery();
        transaction.Commit();
        return message;
    }

    public IReadOnlyList<ChatMessage> ListMessages(Guid sessionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,session_id,sequence,role,content,content_json,status,created_at FROM messages WHERE session_id=$id ORDER BY sequence;";
        command.Parameters.AddWithValue("$id", sessionId.ToString());
        var messages = new List<ChatMessage>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) messages.Add(ReadMessage(reader));
        return messages;
    }

    public ChatMessage UpdateMessage(Guid messageId, string content, string contentJson, MessageStatus status)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE messages SET content=$content,content_json=$json,status=$status WHERE id=$id;";
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$json", contentJson);
        command.Parameters.AddWithValue("$status", status.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$id", messageId.ToString());
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("消息不存在");
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT id,session_id,sequence,role,content,content_json,status,created_at FROM messages WHERE id=$id;";
        read.Parameters.AddWithValue("$id", messageId.ToString());
        using var reader = read.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("消息不存在");
        return ReadMessage(reader);
    }

    public CreationDraft? GetDraft(Guid draftId)
    {
        using var connection = Open();
        return GetDraft(connection, null, draftId);
    }

    public CreationDraft? GetDraftBySession(Guid sessionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = ActiveSessionDraftSql;
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        var value = command.ExecuteScalar()?.ToString();
        return value is null ? null : GetDraft(connection, null, System.Guid.Parse(value));
    }

    public CreationDraft CreateDraft(Guid sessionId, DraftContent content, string platformId = PlatformIds.Xiaohongshu)
    {
        if (!PlatformIds.IsAuthoringPlatform(platformId)) throw new InvalidOperationException($"不支持的平台：{platformId}");
        content = content.Normalize();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (GetSession(connection, transaction, sessionId) is null) throw new InvalidOperationException("对话不存在");
        var now = DateTimeOffset.UtcNow;
        var creationId = Guid.NewGuid();
        var draftId = Guid.NewGuid();
        InsertCreationAndDraft(connection, transaction, creationId, draftId, sessionId, content, now, platformId);
        ReplaceAssets(connection, transaction, draftId, content.AssetIds);
        TouchSession(connection, transaction, sessionId, SessionTitleFor(content), now);
        transaction.Commit();
        return GetDraft(connection, null, draftId)!;
    }

    public IReadOnlyList<CreationDraft> ListDraftsByCreation(Guid creationId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT d.id FROM platform_drafts d WHERE d.creation_id=$creation ORDER BY d.created_at, d.rowid;";
        command.Parameters.AddWithValue("$creation", creationId.ToString());
        var ids = new List<Guid>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) ids.Add(ReadGuid(reader, 0));
        }
        return ids.Select(id => GetDraft(connection, null, id)!).ToArray();
    }

    public IReadOnlyList<CreationDraft> ListDraftsBySession(Guid sessionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT d.id FROM platform_drafts d JOIN creations c ON c.id=d.creation_id WHERE c.session_id=$session ORDER BY c.updated_at DESC, c.rowid DESC, d.created_at, d.rowid;";
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        var ids = new List<Guid>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) ids.Add(ReadGuid(reader, 0));
        }
        return ids.Select(id => GetDraft(connection, null, id)!).ToArray();
    }

    public Guid? GetActiveCreationId(Guid sessionId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM creations WHERE session_id=$session ORDER BY updated_at DESC, rowid DESC LIMIT 1;";
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        return command.ExecuteScalar()?.ToString() is { Length: > 0 } id ? System.Guid.Parse(id) : null;
    }

    public Guid? GetPrimaryDraftId(Guid creationId)
    {
        using var connection = Open();
        return GetPrimaryDraftId(connection, null, creationId);
    }

    private static Guid? GetPrimaryDraftId(SqliteConnection connection, SqliteTransaction? transaction, Guid creationId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE((SELECT d1.id FROM platform_drafts d1 WHERE d1.id=c.primary_draft_id AND d1.creation_id=$creation), (SELECT d2.id FROM platform_drafts d2 WHERE d2.creation_id=$creation ORDER BY d2.created_at, d2.rowid LIMIT 1)) FROM creations c WHERE c.id=$creation;";
        command.Parameters.AddWithValue("$creation", creationId.ToString());
        return command.ExecuteScalar()?.ToString() is { Length: > 0 } id ? System.Guid.Parse(id) : null;
    }

    public CreationDraft CreateVariant(Guid creationId, DraftContent content, string platformId, Guid? derivedFromDraftId = null, DraftContent? derivedBaseSnapshot = null)
    {
        if (!PlatformIds.IsAuthoringPlatform(platformId)) throw new InvalidOperationException($"不支持的平台：{platformId}");
        content = content.Normalize();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var sessionId = GetCreationSessionId(connection, transaction, creationId) ?? throw new InvalidOperationException("作品不存在");
        var existing = connection.CreateCommand();
        existing.Transaction = transaction;
        existing.CommandText = "SELECT 1 FROM platform_drafts WHERE creation_id=$creation AND platform_id=$platform;";
        existing.Parameters.AddWithValue("$creation", creationId.ToString());
        existing.Parameters.AddWithValue("$platform", platformId);
        if (existing.ExecuteScalar() is not null) throw new InvalidOperationException($"当前作品已有{PlatformIds.ShortName(platformId)}版本");

        var now = DateTimeOffset.UtcNow;
        var draftId = Guid.NewGuid();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO platform_drafts(id,creation_id,platform_id,title,body,tags_json,revision,status,created_at,updated_at,derived_from_draft_id,derived_base_snapshot_json,platform_options_json)
                VALUES($draft,$creation,$platform,$title,$body,$topics,1,'draft',$now,$now,$derivedFrom,$derivedBase,$options);
                UPDATE creations SET primary_draft_id=COALESCE(primary_draft_id,$draft), updated_at=$now WHERE id=$creation;
                """;
            command.Parameters.AddWithValue("$draft", draftId.ToString());
            command.Parameters.AddWithValue("$creation", creationId.ToString());
            command.Parameters.AddWithValue("$platform", platformId);
            command.Parameters.AddWithValue("$title", content.Title);
            command.Parameters.AddWithValue("$body", content.Body);
            command.Parameters.AddWithValue("$topics", Json(content.Topics));
            command.Parameters.AddWithValue("$now", Text(now));
            command.Parameters.AddWithValue("$derivedFrom", (object?)derivedFromDraftId?.ToString() ?? DBNull.Value);
            command.Parameters.AddWithValue("$derivedBase", derivedBaseSnapshot is null ? DBNull.Value : Json(derivedBaseSnapshot));
            command.Parameters.AddWithValue("$options", content.Options is null ? DBNull.Value : Json(content.Options));
            command.ExecuteNonQuery();
        }
        ReplaceAssets(connection, transaction, draftId, content.AssetIds);
        TouchSession(connection, transaction, sessionId, SessionTitleFor(content), now);
        transaction.Commit();
        return GetDraft(connection, null, draftId)!;
    }

    public CreationDraft ApplyVariantSync(Guid draftId, Guid sourceDraftId, long expectedTargetRevision, DraftContent content, DraftChangeKind kind, string summary, bool trackHistory)
    {
        content = content.Normalize();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = GetDraft(connection, transaction, draftId) ?? throw new InvalidOperationException("创作不存在");
        var source = GetDraft(connection, transaction, sourceDraftId) ?? throw new InvalidOperationException("源草稿不存在");
        if (source.CreationId != current.CreationId) throw new InvalidOperationException("源草稿与目标版本不属于同一作品");
        EnsureEditable(current, expectedTargetRevision);
        content = content with { Options = current.Content.Options };
        EnsureAssetsExist(connection, transaction, content.AssetIds);
        var now = DateTimeOffset.UtcNow;
        var newRevision = current.Revision + 1;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE platform_drafts SET title=$title,body=$body,tags_json=$topics,revision=$revision,updated_at=$now,derived_from_draft_id=$source,derived_base_snapshot_json=$baseline,platform_options_json=$options
                WHERE id=$draft AND revision=$expected AND status='draft';
                """;
            command.Parameters.AddWithValue("$title", content.Title);
            command.Parameters.AddWithValue("$body", content.Body);
            command.Parameters.AddWithValue("$topics", Json(content.Topics));
            command.Parameters.AddWithValue("$now", Text(now));
            command.Parameters.AddWithValue("$revision", newRevision);
            command.Parameters.AddWithValue("$draft", draftId.ToString());
            command.Parameters.AddWithValue("$expected", expectedTargetRevision);
            command.Parameters.AddWithValue("$source", sourceDraftId.ToString());
            command.Parameters.AddWithValue("$baseline", Json(content));
            command.Parameters.AddWithValue("$options", content.Options is null ? DBNull.Value : Json(content.Options));
            if (command.ExecuteNonQuery() != 1)
            {
                var latest = GetDraft(connection, transaction, draftId);
                if (latest is not null && latest.Status != DraftStatus.Draft) throw new DraftLockedException();
                throw new RevisionConflictException(latest?.Revision ?? expectedTargetRevision);
            }
        }
        var isPrimary = GetPrimaryDraftId(connection, transaction, current.CreationId) == draftId;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = isPrimary
                ? "UPDATE creations SET title=$title,body=$body,topics_json=$topics,revision=revision+1,updated_at=$now WHERE id=$creation;"
                : "UPDATE creations SET updated_at=$now WHERE id=$creation;";
            command.Parameters.AddWithValue("$title", content.Title);
            command.Parameters.AddWithValue("$body", content.Body);
            command.Parameters.AddWithValue("$topics", Json(content.Topics));
            command.Parameters.AddWithValue("$now", Text(now));
            command.Parameters.AddWithValue("$creation", current.CreationId.ToString());
            command.ExecuteNonQuery();
        }
        ReplaceAssets(connection, transaction, draftId, content.AssetIds);
        if (trackHistory)
        {
            InsertRevision(connection, transaction, draftId, current.Revision, newRevision, kind, summary, current.Content, content, now);
        }
        TouchSession(connection, transaction, current.SessionId, "", now);
        transaction.Commit();
        return GetDraft(connection, null, draftId)!;
    }

    private static Guid? GetCreationSessionId(SqliteConnection connection, SqliteTransaction? transaction, Guid creationId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT session_id FROM creations WHERE id=$creation;";
        command.Parameters.AddWithValue("$creation", creationId.ToString());
        return command.ExecuteScalar()?.ToString() is { Length: > 0 } id ? System.Guid.Parse(id) : null;
    }

    public CreationDraft UpdateDraft(Guid draftId, long expectedRevision, DraftContent content, DraftChangeKind kind, string summary, bool trackHistory)
    {
        content = content.Normalize();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = GetDraft(connection, transaction, draftId) ?? throw new InvalidOperationException("创作不存在");
        EnsureEditable(current, expectedRevision);
        EnsureAssetsExist(connection, transaction, content.AssetIds);
        var now = DateTimeOffset.UtcNow;
        var newRevision = current.Revision + 1;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE platform_drafts SET title=$title,body=$body,tags_json=$topics,revision=$revision,updated_at=$now,platform_options_json=$options WHERE id=$draft AND revision=$expected AND status='draft';";
            command.Parameters.AddWithValue("$options", content.Options is null ? DBNull.Value : Json(content.Options));
            command.Parameters.AddWithValue("$title", content.Title);
            command.Parameters.AddWithValue("$body", content.Body);
            command.Parameters.AddWithValue("$topics", Json(content.Topics));
            command.Parameters.AddWithValue("$now", Text(now));
            command.Parameters.AddWithValue("$revision", newRevision);
            command.Parameters.AddWithValue("$draft", draftId.ToString());
            command.Parameters.AddWithValue("$expected", expectedRevision);
            if (command.ExecuteNonQuery() != 1)
            {
                var latest = GetDraft(connection, transaction, draftId);
                throw new RevisionConflictException(latest?.Revision ?? expectedRevision);
            }
        }
        var isPrimary = GetPrimaryDraftId(connection, transaction, current.CreationId) == draftId;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = isPrimary
                ? "UPDATE creations SET title=$title,body=$body,topics_json=$topics,revision=revision+1,updated_at=$now WHERE id=$creation;"
                : "UPDATE creations SET updated_at=$now WHERE id=$creation;";
            command.Parameters.AddWithValue("$title", content.Title);
            command.Parameters.AddWithValue("$body", content.Body);
            command.Parameters.AddWithValue("$topics", Json(content.Topics));
            command.Parameters.AddWithValue("$now", Text(now));
            command.Parameters.AddWithValue("$creation", current.CreationId.ToString());
            command.ExecuteNonQuery();
        }
        ReplaceAssets(connection, transaction, draftId, content.AssetIds);
        if (trackHistory)
        {
            InsertRevision(connection, transaction, draftId, current.Revision, newRevision, kind, summary, current.Content, content, now);
        }
        TouchSession(connection, transaction, current.SessionId, SessionTitleFor(content), now);
        transaction.Commit();
        return GetDraft(connection, null, draftId)!;
    }

    public DraftRevision? GetLatestTrackedRevision(Guid draftId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,draft_id,base_revision,result_revision,kind,summary,before_json,after_json,created_at
            FROM draft_revisions WHERE draft_id=$id ORDER BY created_at DESC,result_revision DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", draftId.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRevision(reader) : null;
    }

    public CreationDraft CopyDraft(Guid draftId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var source = GetDraft(connection, transaction, draftId) ?? throw new InvalidOperationException("创作不存在");
        var now = DateTimeOffset.UtcNow;
        var sessionId = Guid.NewGuid();
        var baseTitle = SessionTitleFor(source.Content);
        var sessionTitle = (baseTitle.Length == 0 ? "未命名创作" : baseTitle) + "（副本）";
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO creative_sessions(id,title,created_at,updated_at) VALUES($id,$title,$now,$now);";
            command.Parameters.AddWithValue("$id", sessionId.ToString());
            command.Parameters.AddWithValue("$title", sessionTitle);
            command.Parameters.AddWithValue("$now", Text(now));
            command.ExecuteNonQuery();
        }
        // 推文没有标题字段，复制时不把「（副本）」写进推文正文或备注标题。
        var content = source.PlatformId == PlatformIds.Twitter
            ? source.Content
            : source.Content with { Title = sessionTitle };
        var creationId = Guid.NewGuid();
        var newDraftId = Guid.NewGuid();
        InsertCreationAndDraft(connection, transaction, creationId, newDraftId, sessionId, content, now, source.PlatformId);
        ReplaceAssets(connection, transaction, newDraftId, content.AssetIds);
        InsertRevision(connection, transaction, newDraftId, 0, 1, DraftChangeKind.Copied, "复制已提交或历史创作", DraftContent.Empty, content, now);
        transaction.Commit();
        return GetDraft(connection, null, newDraftId)!;
    }

    public CreationDraft DeriveDraft(Guid draftId, string targetPlatformId)
    {
        if (!PlatformIds.IsAuthoringPlatform(targetPlatformId)) throw new InvalidOperationException($"不支持的平台：{targetPlatformId}");
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var source = GetDraft(connection, transaction, draftId) ?? throw new InvalidOperationException("创作不存在");
        if (source.PlatformId == targetPlatformId) throw new InvalidOperationException("派生的目标平台不能与原草稿相同");
        using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT 1 FROM platform_drafts WHERE creation_id=$creation AND platform_id=$platform;";
            check.Parameters.AddWithValue("$creation", source.CreationId.ToString());
            check.Parameters.AddWithValue("$platform", targetPlatformId);
            if (check.ExecuteScalar() is not null) throw new InvalidOperationException($"当前作品已有{PlatformIds.ShortName(targetPlatformId)}版本");
        }

        var now = DateTimeOffset.UtcNow;
        var preparation = VariantContentPreparer.Prepare(source.Content, targetPlatformId);
        var content = preparation.Content;
        var newDraftId = Guid.NewGuid();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO platform_drafts(id,creation_id,platform_id,title,body,tags_json,revision,status,created_at,updated_at,derived_from_draft_id,derived_base_snapshot_json,platform_options_json)
                VALUES($draft,$creation,$platform,$title,$body,$topics,1,'draft',$now,$now,$derivedFrom,$derivedBase,$options);
                UPDATE creations SET updated_at=$now WHERE id=$creation;
                """;
            command.Parameters.AddWithValue("$draft", newDraftId.ToString());
            command.Parameters.AddWithValue("$creation", source.CreationId.ToString());
            command.Parameters.AddWithValue("$platform", targetPlatformId);
            command.Parameters.AddWithValue("$title", content.Title);
            command.Parameters.AddWithValue("$body", content.Body);
            command.Parameters.AddWithValue("$topics", Json(content.Topics));
            command.Parameters.AddWithValue("$now", Text(now));
            command.Parameters.AddWithValue("$derivedFrom", draftId.ToString());
            command.Parameters.AddWithValue("$derivedBase", Json(content));
            command.Parameters.AddWithValue("$options", content.Options is null ? DBNull.Value : Json(content.Options));
            command.ExecuteNonQuery();
        }
        ReplaceAssets(connection, transaction, newDraftId, content.AssetIds);
        InsertRevision(connection, transaction, newDraftId, 0, 1, DraftChangeKind.Copied, $"跨平台派生为{PlatformIds.ShortName(targetPlatformId)}版本", source.Content, content, now);
        TouchSession(connection, transaction, source.SessionId, "", now);
        transaction.Commit();
        return GetDraft(connection, null, newDraftId)!;
    }

    public void SetDraftStatus(Guid draftId, DraftStatus status)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE platform_drafts SET status=$status,updated_at=$now WHERE id=$id;";
        command.Parameters.AddWithValue("$status", status.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$now", Text(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", draftId.ToString());
        command.ExecuteNonQuery();
    }

    public LocalAsset RegisterAsset(string path, string originalName, string mediaType, long byteLength)
    {
        var asset = new LocalAsset(Guid.NewGuid(), path, originalName, mediaType, byteLength, DateTimeOffset.UtcNow);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO assets(id,path,original_name,media_type,byte_length,created_at) VALUES($id,$path,$name,$type,$length,$created);";
        command.Parameters.AddWithValue("$id", asset.Id.ToString());
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$name", originalName);
        command.Parameters.AddWithValue("$type", mediaType);
        command.Parameters.AddWithValue("$length", byteLength);
        command.Parameters.AddWithValue("$created", Text(asset.CreatedAt));
        command.ExecuteNonQuery();
        return asset;
    }

    public IReadOnlyList<LocalAsset> GetAssets(IEnumerable<Guid> assetIds)
    {
        var ids = assetIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        using var connection = Open();
        var result = new Dictionary<Guid, LocalAsset>();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,path,original_name,media_type,byte_length,created_at FROM assets;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var asset = new LocalAsset(ReadGuid(reader, 0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4), Date(reader, 5));
            if (ids.Contains(asset.Id)) result[asset.Id] = asset;
        }
        return ids.Select(id => result.TryGetValue(id, out var asset) ? asset : throw new InvalidOperationException("素材记录不存在")).ToArray();
    }

    public PublishConfirmation PreparePublish(Guid draftId, long expectedRevision)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var draft = GetDraft(connection, transaction, draftId) ?? throw new InvalidOperationException("创作不存在");
        EnsureEditable(draft, expectedRevision);
        var now = DateTimeOffset.UtcNow;
        using (var expire = connection.CreateCommand())
        {
            expire.Transaction = transaction;
            expire.CommandText = "UPDATE publish_confirmations SET status='expired',resolved_at=$now WHERE draft_id=$draft AND status='pending';";
            expire.Parameters.AddWithValue("$now", Text(now));
            expire.Parameters.AddWithValue("$draft", draftId.ToString());
            expire.ExecuteNonQuery();
        }
        var confirmation = new PublishConfirmation(Guid.NewGuid(), draftId, expectedRevision, draft.Content, PublishTarget.Unconfirmed, PublishConfirmationStatus.Pending, now, null);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO publish_confirmations(id,draft_id,draft_revision,snapshot_json,target_fingerprint,target_name,account_id,status,created_at,resolved_at)
            VALUES($id,$draft,$revision,$snapshot,$fingerprint,$name,NULL,'pending',$created,NULL);
            """;
        command.Parameters.AddWithValue("$id", confirmation.Id.ToString());
        command.Parameters.AddWithValue("$draft", draftId.ToString());
        command.Parameters.AddWithValue("$revision", expectedRevision);
        command.Parameters.AddWithValue("$snapshot", Json(draft.Content));
        command.Parameters.AddWithValue("$fingerprint", confirmation.Target.Fingerprint);
        command.Parameters.AddWithValue("$name", confirmation.Target.DisplayName);
        command.Parameters.AddWithValue("$created", Text(now));
        command.ExecuteNonQuery();
        transaction.Commit();
        return confirmation;
    }

    public PublishConfirmation? GetPublishConfirmation(Guid confirmationId)
    {
        using var connection = Open();
        return GetConfirmation(connection, null, confirmationId);
    }

    public PublishConfirmation BindPublishTarget(Guid confirmationId, PublishTarget target)
    {
        if (!target.IsConfirmed) throw new PublishConfirmationException("发布账号尚未确认");
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var current = GetConfirmation(connection, transaction, confirmationId) ?? throw new PublishConfirmationException("发布确认不存在");
        if (current.Status != PublishConfirmationStatus.Pending) throw new PublishConfirmationException("发布确认已失效");
        if (current.Target.IsConfirmed && current.Target.Fingerprint != target.Fingerprint) throw new PublishConfirmationException("发布目标已变化，请重新发起发布");
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE publish_confirmations SET target_fingerprint=$fingerprint,target_name=$name,account_id=$account WHERE id=$id AND status='pending';";
        command.Parameters.AddWithValue("$fingerprint", target.Fingerprint);
        command.Parameters.AddWithValue("$name", target.DisplayName);
        command.Parameters.AddWithValue("$account", target.AccountId);
        command.Parameters.AddWithValue("$id", confirmationId.ToString());
        command.ExecuteNonQuery();
        transaction.Commit();
        return GetConfirmation(connection, null, confirmationId)!;
    }

    public PublishConfirmation CancelPublish(Guid confirmationId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE publish_confirmations SET status='cancelled',resolved_at=$now WHERE id=$id AND status='pending';";
        command.Parameters.AddWithValue("$now", Text(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", confirmationId.ToString());
        command.ExecuteNonQuery();
        return GetConfirmation(connection, null, confirmationId) ?? throw new PublishConfirmationException("发布确认不存在");
    }

    public PublishTask ConfirmPublish(Guid confirmationId, long expectedRevision, string expectedTargetFingerprint)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var confirmation = GetConfirmation(connection, transaction, confirmationId) ?? throw new PublishConfirmationException("发布确认不存在");
        if (confirmation.Status != PublishConfirmationStatus.Pending) throw new PublishConfirmationException("这次发布确认已处理，请重新发起");
        var draft = GetDraft(connection, transaction, confirmation.DraftId) ?? throw new InvalidOperationException("创作不存在");
        if (draft.Revision != expectedRevision || confirmation.DraftRevision != expectedRevision || draft.Status != DraftStatus.Draft)
        {
            ExpireConfirmation(connection, transaction, confirmationId);
            transaction.Commit();
            throw new PublishConfirmationException("草稿已变化，请重新核对后发起发布");
        }
        if (confirmation.Target.Fingerprint != expectedTargetFingerprint) throw new PublishConfirmationException("发布目标已变化，请重新核对");
        var now = DateTimeOffset.UtcNow;
        var task = new PublishTask(Guid.NewGuid(), draft.Id, confirmationId, draft.PlatformId, PublishRunStatus.Queued, "{}", null, false, now, now);
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE publish_confirmations SET status='accepted',resolved_at=$now WHERE id=$confirmation AND status='pending';";
            command.Parameters.AddWithValue("$now", Text(now));
            command.Parameters.AddWithValue("$confirmation", confirmationId.ToString());
            if (command.ExecuteNonQuery() != 1) throw new PublishConfirmationException("这次发布确认已处理，请重新发起");
        }
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE platform_drafts SET status='publishing',updated_at=$now WHERE id=$draft AND status='draft' AND revision=$revision;";
            command.Parameters.AddWithValue("$now", Text(now));
            command.Parameters.AddWithValue("$draft", draft.Id.ToString());
            command.Parameters.AddWithValue("$revision", expectedRevision);
            if (command.ExecuteNonQuery() != 1) throw new PublishConfirmationException("草稿已变化，请重新核对后发起发布");
        }
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO publish_tasks(id,draft_id,confirmation_id,platform_id,status,adapter_state_json,message,commit_attempted,created_at,updated_at)
                VALUES($id,$draft,$confirmation,$platform,'queued','{}',NULL,0,$now,$now);
                """;
            command.Parameters.AddWithValue("$now", Text(now));
            command.Parameters.AddWithValue("$confirmation", confirmationId.ToString());
            command.Parameters.AddWithValue("$draft", draft.Id.ToString());
            command.Parameters.AddWithValue("$id", task.Id.ToString());
            command.Parameters.AddWithValue("$platform", task.PlatformId);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return task;
    }

    public PublishBatchResult PrepareBatch(Guid creationId, IReadOnlyList<Guid> draftIds)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var drafts = new List<CreationDraft>();
        var seenDrafts = new HashSet<Guid>();
        var excluded = new List<ExcludedBatchVariant>();
        foreach (var draftId in draftIds)
        {
            if (!seenDrafts.Add(draftId)) continue;
            var draft = GetDraft(connection, transaction, draftId);
            if (draft is null) { excluded.Add(new ExcludedBatchVariant(draftId, "草稿不存在")); continue; }
            if (draft.CreationId != creationId) throw new InvalidOperationException("不同作品的平台版本不能混入同一个批次");
            if (draft.Status != DraftStatus.Draft)
            {
                excluded.Add(new ExcludedBatchVariant(draft.Id, draft.Status switch
                {
                    DraftStatus.Submitted => "该平台版本已提交并锁定",
                    DraftStatus.Publishing => "该平台版本正在发布中",
                    DraftStatus.NeedsHuman => "该平台版本处于需人工核对锁定状态",
                    _ => "该平台版本当前不可发布",
                }));
                continue;
            }
            drafts.Add(draft);
        }
        if (drafts.Count == 0) throw new InvalidOperationException("没有可纳入批次发布的平台版本");

        var now = DateTimeOffset.UtcNow;
        var batch = new PublishBatch(Guid.NewGuid(), creationId, PublishBatchStatus.Pending, drafts.Count, 0, now, null, null);
        using (var insertBatch = connection.CreateCommand())
        {
            insertBatch.Transaction = transaction;
            insertBatch.CommandText = "INSERT INTO publish_batches(id,creation_id,status,total_count,succeeded_count,created_at,started_at,finished_at) VALUES($id,$creation,'pending',$total,0,$now,NULL,NULL);";
            insertBatch.Parameters.AddWithValue("$id", batch.Id.ToString());
            insertBatch.Parameters.AddWithValue("$creation", creationId.ToString());
            insertBatch.Parameters.AddWithValue("$total", batch.TotalCount);
            insertBatch.Parameters.AddWithValue("$now", Text(now));
            insertBatch.ExecuteNonQuery();
        }

        var confirmations = new List<PublishConfirmation>();
        foreach (var draft in drafts)
        {
            using (var expire = connection.CreateCommand())
            {
                expire.Transaction = transaction;
                expire.CommandText = "UPDATE publish_confirmations SET status='expired',resolved_at=$now WHERE draft_id=$draft AND status='pending';";
                expire.Parameters.AddWithValue("$now", Text(now));
                expire.Parameters.AddWithValue("$draft", draft.Id.ToString());
                expire.ExecuteNonQuery();
            }
            var confirmation = new PublishConfirmation(Guid.NewGuid(), draft.Id, draft.Revision, draft.Content, PublishTarget.Unconfirmed, PublishConfirmationStatus.Pending, now, null, batch.Id);
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO publish_confirmations(id,draft_id,draft_revision,snapshot_json,target_fingerprint,target_name,account_id,status,created_at,resolved_at,batch_id)
                    VALUES($id,$draft,$revision,$snapshot,$fingerprint,$name,NULL,'pending',$created,NULL,$batch);
                    """;
                command.Parameters.AddWithValue("$id", confirmation.Id.ToString());
                command.Parameters.AddWithValue("$draft", confirmation.DraftId.ToString());
                command.Parameters.AddWithValue("$revision", confirmation.DraftRevision);
                command.Parameters.AddWithValue("$snapshot", Json(confirmation.Snapshot));
                command.Parameters.AddWithValue("$fingerprint", confirmation.Target.Fingerprint);
                command.Parameters.AddWithValue("$name", confirmation.Target.DisplayName);
                command.Parameters.AddWithValue("$created", Text(confirmation.CreatedAt));
                command.Parameters.AddWithValue("$batch", batch.Id.ToString());
                command.ExecuteNonQuery();
            }
            confirmations.Add(confirmation);
        }
        TouchCreationUpdatedAt(connection, transaction, creationId, now);
        transaction.Commit();
        return new PublishBatchResult(batch.Id, batch, confirmations, excluded);
    }

    private static void TouchCreationUpdatedAt(SqliteConnection connection, SqliteTransaction transaction, Guid creationId, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE creations SET updated_at=$now WHERE id=$creation;";
        command.Parameters.AddWithValue("$now", Text(now));
        command.Parameters.AddWithValue("$creation", creationId.ToString());
        command.ExecuteNonQuery();
    }

    public PublishBatch? GetPublishBatch(Guid batchId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,creation_id,status,total_count,succeeded_count,created_at,started_at,finished_at FROM publish_batches WHERE id=$id;";
        command.Parameters.AddWithValue("$id", batchId.ToString());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new PublishBatch(ReadGuid(reader, 0), ReadGuid(reader, 1), Enum.Parse<PublishBatchStatus>(reader.GetString(2), true), reader.GetInt32(3), reader.GetInt32(4), Date(reader, 5), reader.IsDBNull(6) ? null : Date(reader, 6), reader.IsDBNull(7) ? null : Date(reader, 7));
    }

    public void SavePublishBatch(PublishBatch batch)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE publish_batches SET status=$status,total_count=$total,succeeded_count=$succeeded,started_at=$started,finished_at=$finished WHERE id=$id;";
        command.Parameters.AddWithValue("$status", batch.Status.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$total", batch.TotalCount);
        command.Parameters.AddWithValue("$succeeded", batch.SucceededCount);
        command.Parameters.AddWithValue("$started", batch.StartedAt is { } s ? Text(s) : DBNull.Value);
        command.Parameters.AddWithValue("$finished", batch.FinishedAt is { } f ? Text(f) : DBNull.Value);
        command.Parameters.AddWithValue("$id", batch.Id.ToString());
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<PublishConfirmation> ListPublishConfirmationsByBatch(Guid batchId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM publish_confirmations WHERE batch_id=$batch ORDER BY rowid;";
        command.Parameters.AddWithValue("$batch", batchId.ToString());
        var ids = new List<Guid>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) ids.Add(ReadGuid(reader, 0));
        }
        var result = new List<PublishConfirmation>();
        foreach (var id in ids)
        {
            if (GetConfirmation(connection, null, id) is { } confirmation) result.Add(confirmation);
        }
        return result;
    }

    public IReadOnlyList<PublishTask> ListPublishTasksByBatch(Guid batchId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = TaskSelectColumns + " WHERE batch_id=$batch ORDER BY batch_ordinal;";
        command.Parameters.AddWithValue("$batch", batchId.ToString());
        var result = new List<PublishTask>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(ReadTask(reader));
        return result;
    }

    public PublishTask? GetLatestPublishTaskForDraft(Guid draftId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = TaskSelectColumns + " WHERE draft_id=$draft ORDER BY created_at DESC, rowid DESC LIMIT 1;";
        command.Parameters.AddWithValue("$draft", draftId.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadTask(reader) : null;
    }

    public IReadOnlyList<PublishTask> CancelUnstartedBatchTasks(Guid batchId, IReadOnlyList<Guid> taskIds)
    {
        if (taskIds.Count == 0) return [];
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow;
        foreach (var taskId in taskIds.Distinct())
        {
            Guid? draftId = null;
            using (var query = connection.CreateCommand())
            {
                query.Transaction = transaction;
                query.CommandText = "SELECT draft_id FROM publish_tasks WHERE id=$id AND batch_id=$batch AND status='queued';";
                query.Parameters.AddWithValue("$id", taskId.ToString());
                query.Parameters.AddWithValue("$batch", batchId.ToString());
                draftId = query.ExecuteScalar()?.ToString() is { Length: > 0 } d ? System.Guid.Parse(d) : null;
            }
            if (draftId is null) continue;

            using (var updateTask = connection.CreateCommand())
            {
                updateTask.Transaction = transaction;
                updateTask.CommandText = "UPDATE publish_tasks SET status='cancelled',message='已取消未开始的平台任务',updated_at=$now WHERE id=$id AND status='queued';";
                updateTask.Parameters.AddWithValue("$now", Text(now));
                updateTask.Parameters.AddWithValue("$id", taskId.ToString());
                updateTask.ExecuteNonQuery();
            }
            using (var updateDraft = connection.CreateCommand())
            {
                updateDraft.Transaction = transaction;
                updateDraft.CommandText = "UPDATE platform_drafts SET status='draft',updated_at=$now WHERE id=$draft AND status='publishing';";
                updateDraft.Parameters.AddWithValue("$now", Text(now));
                updateDraft.Parameters.AddWithValue("$draft", draftId.Value.ToString());
                updateDraft.ExecuteNonQuery();
            }
        }
        transaction.Commit();
        return ListPublishTasksByBatch(batchId).Where(t => taskIds.Contains(t.Id) && t.Status == PublishRunStatus.Cancelled).ToArray();
    }

    public IReadOnlyList<PublishTask> ConfirmBatchPublish(Guid batchId, IReadOnlyList<Guid> confirmationIds)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var batch = GetPublishBatchForUpdate(connection, transaction, batchId) ?? throw new PublishConfirmationException("发布批次不存在");
        if (batch.Status != PublishBatchStatus.Pending) throw new PublishConfirmationException("这次批次确认已处理，请重新发起");
        if (confirmationIds.Count == 0) throw new PublishConfirmationException("请至少勾选一个要发布的平台版本");

        var now = DateTimeOffset.UtcNow;
        var tasks = new List<PublishTask>();
        var ordinal = 0;
        foreach (var confirmationId in confirmationIds.Distinct())
        {
            ordinal++;
            var confirmation = GetConfirmation(connection, transaction, confirmationId) ?? throw new PublishConfirmationException("发布确认不存在");
            if (confirmation.BatchId != batchId) throw new PublishConfirmationException("确认单不属于当前批次");
            if (confirmation.Status != PublishConfirmationStatus.Pending) throw new PublishConfirmationException("这次发布确认已处理，请重新发起");
            var draft = GetDraft(connection, transaction, confirmation.DraftId) ?? throw new InvalidOperationException("创作不存在");
            if (draft.Revision != confirmation.DraftRevision || draft.Status != DraftStatus.Draft)
                throw new PublishConfirmationException("草稿已变化或已锁定，请重新核对后发起发布");

            using (var updateConfirmation = connection.CreateCommand())
            {
                updateConfirmation.Transaction = transaction;
                updateConfirmation.CommandText = "UPDATE publish_confirmations SET status='accepted',resolved_at=$now WHERE id=$id AND status='pending';";
                updateConfirmation.Parameters.AddWithValue("$now", Text(now));
                updateConfirmation.Parameters.AddWithValue("$id", confirmationId.ToString());
                if (updateConfirmation.ExecuteNonQuery() != 1) throw new PublishConfirmationException("这次发布确认已处理，请重新发起");
            }
            using (var updateDraft = connection.CreateCommand())
            {
                updateDraft.Transaction = transaction;
                updateDraft.CommandText = "UPDATE platform_drafts SET status='publishing',updated_at=$now WHERE id=$draft AND status='draft' AND revision=$revision;";
                updateDraft.Parameters.AddWithValue("$now", Text(now));
                updateDraft.Parameters.AddWithValue("$draft", draft.Id.ToString());
                updateDraft.Parameters.AddWithValue("$revision", confirmation.DraftRevision);
                if (updateDraft.ExecuteNonQuery() != 1) throw new PublishConfirmationException("草稿已变化，请重新核对后发起发布");
            }

            var task = new PublishTask(Guid.NewGuid(), draft.Id, confirmationId, draft.PlatformId, PublishRunStatus.Queued, "{}", null, false, now, now, batchId, ordinal);
            using (var insertTask = connection.CreateCommand())
            {
                insertTask.Transaction = transaction;
                insertTask.CommandText = """
                    INSERT INTO publish_tasks(id,draft_id,confirmation_id,platform_id,status,adapter_state_json,message,commit_attempted,created_at,updated_at,batch_id,batch_ordinal)
                    VALUES($id,$draft,$confirmation,$platform,'queued','{}',NULL,0,$now,$now,$batch,$ordinal);
                    """;
                insertTask.Parameters.AddWithValue("$id", task.Id.ToString());
                insertTask.Parameters.AddWithValue("$draft", task.DraftId.ToString());
                insertTask.Parameters.AddWithValue("$confirmation", task.ConfirmationId.ToString());
                insertTask.Parameters.AddWithValue("$platform", task.PlatformId);
                insertTask.Parameters.AddWithValue("$now", Text(now));
                insertTask.Parameters.AddWithValue("$batch", batchId.ToString());
                insertTask.Parameters.AddWithValue("$ordinal", ordinal);
                insertTask.ExecuteNonQuery();
            }
            tasks.Add(task);
        }

        using (var updateBatch = connection.CreateCommand())
        {
            updateBatch.Transaction = transaction;
            updateBatch.CommandText = "UPDATE publish_batches SET status='queued',total_count=$total WHERE id=$id;";
            updateBatch.Parameters.AddWithValue("$total", tasks.Count);
            updateBatch.Parameters.AddWithValue("$id", batchId.ToString());
            updateBatch.ExecuteNonQuery();
        }
        transaction.Commit();
        return tasks;
    }

    private static PublishBatch? GetPublishBatchForUpdate(SqliteConnection connection, SqliteTransaction transaction, Guid batchId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id,creation_id,status,total_count,succeeded_count,created_at,started_at,finished_at FROM publish_batches WHERE id=$id;";
        command.Parameters.AddWithValue("$id", batchId.ToString());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new PublishBatch(ReadGuid(reader, 0), ReadGuid(reader, 1), Enum.Parse<PublishBatchStatus>(reader.GetString(2), true), reader.GetInt32(3), reader.GetInt32(4), Date(reader, 5), reader.IsDBNull(6) ? null : Date(reader, 6), reader.IsDBNull(7) ? null : Date(reader, 7));
    }

    public IReadOnlyList<PublishTask> ListPublishTasks(int limit)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = TaskSelectColumns + " ORDER BY created_at DESC LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        var result = new List<PublishTask>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(ReadTask(reader));
        return result;
    }

    public IReadOnlyList<PublishTaskOverview> ListPublishTaskOverviews(int limit)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = OverviewSelect + " ORDER BY t.created_at DESC LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        var result = new List<PublishTaskOverview>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(ReadOverview(reader));
        return result;
    }

    public PublishTaskDetail? GetPublishTaskDetail(Guid taskId)
    {
        using var connection = Open();
        PublishTaskOverview? overview;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = OverviewSelect + " WHERE t.id=$id;";
            command.Parameters.AddWithValue("$id", taskId.ToString());
            using var reader = command.ExecuteReader();
            overview = reader.Read() ? ReadOverview(reader) : null;
        }
        if (overview is null) return null;

        var events = new List<AuditEventRecord>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT sequence,kind,detail_json,created_at FROM audit_events WHERE task_id=$id ORDER BY sequence;";
            command.Parameters.AddWithValue("$id", taskId.ToString());
            using var reader = command.ExecuteReader();
            while (reader.Read()) events.Add(new AuditEventRecord(reader.GetInt64(0), Date(reader, 3), reader.GetString(1), reader.GetString(2)));
        }
        return new PublishTaskDetail(overview, GetAssets(overview.Confirmation.Snapshot.AssetIds), events);
    }

    public void RecoverInterruptedPublishTasks()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE platform_drafts SET status='draft',updated_at=$now
            WHERE id IN (SELECT draft_id FROM publish_tasks WHERE status IN ('queued','running'));
            UPDATE publish_tasks SET status='needshuman',commit_attempted=1,message='应用在上次执行期间退出，最终提交状态需要人工核对',updated_at=$now
            WHERE status IN ('queued','running');
            UPDATE publish_batches SET
                status=CASE WHEN (SELECT COUNT(*) FROM publish_tasks t WHERE t.batch_id=publish_batches.id AND t.status='submitted')>0 THEN 'partiallycompleted' ELSE 'cancelled' END,
                succeeded_count=(SELECT COUNT(*) FROM publish_tasks t WHERE t.batch_id=publish_batches.id AND t.status='submitted'),
                finished_at=$now
            WHERE status IN ('queued','running');
            """;
        command.Parameters.AddWithValue("$now", Text(DateTimeOffset.UtcNow));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void SaveActionTicket(string token, string kind, string payloadJson, DateTimeOffset expiresAt)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO action_tickets(token,kind,payload_json,expires_at,consumed) VALUES($token,$kind,$payload,$expires,0);";
        command.Parameters.AddWithValue("$token", token);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$payload", payloadJson);
        command.Parameters.AddWithValue("$expires", Text(expiresAt));
        command.ExecuteNonQuery();
    }

    public string? TryConsumeActionTicket(string token, string kind, DateTimeOffset now)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        // 单条原子 UPDATE...RETURNING：并发下也只有一个调用方能成功核销同一张票据。
        command.CommandText = "UPDATE action_tickets SET consumed=1 WHERE token=$token AND kind=$kind AND consumed=0 AND expires_at >= $now RETURNING payload_json;";
        command.Parameters.AddWithValue("$token", token);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$now", Text(now));
        return command.ExecuteScalar() as string;
    }

    public void SaveAccountProfile(PlatformAccountProfile profile)
    {
        var defaults = profile.DefaultOptions is { } d ? d with { ScheduleEnabled = false, ScheduleTime = null } : null;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO platform_account_profiles(platform_id,account_id,red_id,display_name,remark,default_options_json,created_at,updated_at)
            VALUES($platform,$account,$redId,$display,$remark,$options,$created,$updated)
            ON CONFLICT(platform_id,account_id) DO UPDATE SET red_id=$redId,display_name=$display,remark=$remark,default_options_json=$options,updated_at=$updated;
            """;
        command.Parameters.AddWithValue("$platform", PlatformIds.Xiaohongshu);
        command.Parameters.AddWithValue("$account", profile.AccountId);
        command.Parameters.AddWithValue("$redId", profile.RedId);
        command.Parameters.AddWithValue("$display", profile.DisplayName);
        command.Parameters.AddWithValue("$remark", (object?)profile.Remark ?? DBNull.Value);
        command.Parameters.AddWithValue("$options", defaults is null ? DBNull.Value : Json(defaults));
        command.Parameters.AddWithValue("$created", Text(profile.CreatedAt));
        command.Parameters.AddWithValue("$updated", Text(profile.UpdatedAt));
        command.ExecuteNonQuery();
    }

    public PlatformAccountProfile? GetAccountProfile(string platformId, string accountId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT platform_id,account_id,red_id,display_name,remark,default_options_json,created_at,updated_at FROM platform_account_profiles WHERE platform_id=$platform AND account_id=$account;";
        command.Parameters.AddWithValue("$platform", platformId);
        command.Parameters.AddWithValue("$account", accountId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadAccountProfile(reader) : null;
    }

    public IReadOnlyList<PlatformAccountProfile> ListAccountProfiles(string platformId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT platform_id,account_id,red_id,display_name,remark,default_options_json,created_at,updated_at FROM platform_account_profiles WHERE platform_id=$platform ORDER BY created_at, rowid;";
        command.Parameters.AddWithValue("$platform", platformId);
        using var reader = command.ExecuteReader();
        var list = new List<PlatformAccountProfile>();
        while (reader.Read()) list.Add(ReadAccountProfile(reader));
        return list;
    }

    public void DeleteAccountProfile(string platformId, string accountId)
    {
        using var connection = Open();
        using (var check = connection.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM platform_drafts WHERE platform_options_json LIKE $pattern;";
            check.Parameters.AddWithValue("$pattern", "%\"target_account_id\":\"" + accountId + "\"%");
            if (Convert.ToInt64(check.ExecuteScalar()) > 0)
                throw new InvalidOperationException("该账号档案仍被草稿绑定，请先解除草稿的目标账号绑定后再删除");
        }
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM platform_account_profiles WHERE platform_id=$platform AND account_id=$account;";
        command.Parameters.AddWithValue("$platform", platformId);
        command.Parameters.AddWithValue("$account", accountId);
        command.ExecuteNonQuery();
    }

    private static PlatformAccountProfile ReadAccountProfile(SqliteDataReader reader) => new(
        reader.GetString(1), reader.GetString(2), reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(5) ? null : JsonSerializer.Deserialize<PlatformDraftOptions>(reader.GetString(5), JsonOptions),
        Date(reader, 6), Date(reader, 7));

    public void SaveNoteCommentSnapshot(string platformId, string noteId, string? accountId, DateTimeOffset capturedAt, IReadOnlyList<NoteCommentItem> comments)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO note_comment_snapshots(id,platform_id,note_id,account_id,captured_at,payload_json) VALUES($id,$platform,$noteId,$account,$captured,$payload);";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
        command.Parameters.AddWithValue("$platform", platformId);
        command.Parameters.AddWithValue("$noteId", noteId);
        command.Parameters.AddWithValue("$account", (object?)accountId ?? DBNull.Value);
        command.Parameters.AddWithValue("$captured", Text(capturedAt));
        command.Parameters.AddWithValue("$payload", Json(comments));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<NoteCommentItem> GetLatestNoteComments(string platformId, string noteId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload_json FROM note_comment_snapshots WHERE platform_id=$platform AND note_id=$noteId ORDER BY captured_at DESC, rowid DESC LIMIT 1;";
        command.Parameters.AddWithValue("$platform", platformId);
        command.Parameters.AddWithValue("$noteId", noteId);
        var raw = command.ExecuteScalar() as string;
        return string.IsNullOrEmpty(raw) ? [] : JsonSerializer.Deserialize<List<NoteCommentItem>>(raw, JsonOptions) ?? [];
    }

    public void SavePublicNoteSnapshot(string platformId, string noteId, string? accountId, DateTimeOffset capturedAt, string payloadJson)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO public_note_snapshots(id,platform_id,note_id,account_id,captured_at,payload_json) VALUES($id,$platform,$noteId,$account,$captured,$payload);";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
        command.Parameters.AddWithValue("$platform", platformId);
        command.Parameters.AddWithValue("$noteId", noteId);
        command.Parameters.AddWithValue("$account", (object?)accountId ?? DBNull.Value);
        command.Parameters.AddWithValue("$captured", Text(capturedAt));
        command.Parameters.AddWithValue("$payload", payloadJson);
        command.ExecuteNonQuery();
    }

    public string? GetLatestPublicNoteSnapshot(string platformId, string noteId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload_json FROM public_note_snapshots WHERE platform_id=$platform AND note_id=$noteId ORDER BY captured_at DESC, rowid DESC LIMIT 1;";
        command.Parameters.AddWithValue("$platform", platformId);
        command.Parameters.AddWithValue("$noteId", noteId);
        return command.ExecuteScalar() as string;
    }

    public void SavePublicNoteCommentSnapshot(string platformId, string noteId, string? accountId, DateTimeOffset capturedAt, string payloadJson)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO public_note_comment_snapshots(id,platform_id,note_id,account_id,captured_at,payload_json) VALUES($id,$platform,$noteId,$account,$captured,$payload);";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
        command.Parameters.AddWithValue("$platform", platformId);
        command.Parameters.AddWithValue("$noteId", noteId);
        command.Parameters.AddWithValue("$account", (object?)accountId ?? DBNull.Value);
        command.Parameters.AddWithValue("$captured", Text(capturedAt));
        command.Parameters.AddWithValue("$payload", payloadJson);
        command.ExecuteNonQuery();
    }

    public string? GetLatestPublicNoteCommentSnapshot(string platformId, string noteId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload_json FROM public_note_comment_snapshots WHERE platform_id=$platform AND note_id=$noteId ORDER BY captured_at DESC, rowid DESC LIMIT 1;";
        command.Parameters.AddWithValue("$platform", platformId);
        command.Parameters.AddWithValue("$noteId", noteId);
        return command.ExecuteScalar() as string;
    }

    public void SavePublicInteractionAudit(PublicInteractionAudit audit)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO public_interaction_audits(id,kind,note_id,comment_id,account_id,tab_id,confirmation_mode,result_status,before_state,after_state,executed_at,ticket_id) VALUES($id,$kind,$noteId,$commentId,$account,$tab,$mode,$status,$before,$after,$executed,$ticket);";
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
        command.Parameters.AddWithValue("$kind", audit.Kind);
        command.Parameters.AddWithValue("$noteId", audit.NoteId);
        command.Parameters.AddWithValue("$commentId", (object?)audit.CommentId ?? DBNull.Value);
        command.Parameters.AddWithValue("$account", (object?)audit.AccountId ?? DBNull.Value);
        command.Parameters.AddWithValue("$tab", audit.TabId.HasValue ? (object)audit.TabId.Value : DBNull.Value);
        command.Parameters.AddWithValue("$mode", audit.ConfirmationMode);
        command.Parameters.AddWithValue("$status", audit.ResultStatus);
        command.Parameters.AddWithValue("$before", (object?)audit.BeforeState ?? DBNull.Value);
        command.Parameters.AddWithValue("$after", (object?)audit.AfterState ?? DBNull.Value);
        command.Parameters.AddWithValue("$executed", Text(audit.ExecutedAt));
        command.Parameters.AddWithValue("$ticket", (object?)audit.TicketId ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public int CountPublicInteractionsSince(string kind, string resultStatus, DateTimeOffset since)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM public_interaction_audits WHERE kind=$kind AND result_status=$status AND executed_at >= $since;";
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$status", resultStatus);
        command.Parameters.AddWithValue("$since", Text(since));
        return Convert.ToInt32(command.ExecuteScalar() ?? 0);
    }

    public IReadOnlyList<PublicInteractionAudit> ListRecentPublicInteractionAudits(int limit = 50)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind,note_id,comment_id,account_id,tab_id,confirmation_mode,result_status,before_state,after_state,executed_at,ticket_id FROM public_interaction_audits ORDER BY rowid DESC LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        using var reader = command.ExecuteReader();
        var result = new List<PublicInteractionAudit>();
        while (reader.Read())
        {
            result.Add(new PublicInteractionAudit(
                reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : (ulong)reader.GetInt64(4),
                reader.GetString(5), reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                Date(reader, 9),
                reader.IsDBNull(10) ? null : reader.GetString(10)));
        }
        return result;
    }

    public string? PeekActionTicket(string token, string kind, DateTimeOffset now)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload_json FROM action_tickets WHERE token=$token AND kind=$kind AND consumed=0 AND expires_at >= $now;";
        command.Parameters.AddWithValue("$token", token ?? "");
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$now", Text(now));
        return command.ExecuteScalar() as string;
    }

    public void SaveNoteMetricsSnapshots(IReadOnlyList<NoteMetricsSnapshot> snapshots)
    {
        if (snapshots.Count == 0) return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var snapshot in snapshots)
        {
            var draftId = snapshot.DraftId;
            var creationId = snapshot.CreationId;
            if ((draftId is null || creationId is null) && !string.IsNullOrWhiteSpace(snapshot.NoteId))
            {
                using var lookup = connection.CreateCommand();
                lookup.Transaction = transaction;
                lookup.CommandText = "SELECT id,creation_id FROM platform_drafts WHERE platform_id=$platform AND platform_content_id=$noteId ORDER BY updated_at DESC LIMIT 1;";
                lookup.Parameters.AddWithValue("$platform", snapshot.PlatformId);
                lookup.Parameters.AddWithValue("$noteId", snapshot.NoteId);
                using (var reader = lookup.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        draftId ??= ReadGuid(reader, 0);
                        creationId ??= ReadGuid(reader, 1);
                    }
                }
            }
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO note_metrics_snapshots(id,platform_id,note_id,account_id,draft_id,creation_id,captured_at,impressions,views,likes,collects,comments,shares,follows,completion_rate,title)
                VALUES($id,$platform,$noteId,$account,$draft,$creation,$captured,$imp,$views,$likes,$collects,$comments,$shares,$follows,$completion,$title);
                """;
            command.Parameters.AddWithValue("$id", snapshot.Id.ToString());
            command.Parameters.AddWithValue("$platform", snapshot.PlatformId);
            command.Parameters.AddWithValue("$noteId", snapshot.NoteId);
            command.Parameters.AddWithValue("$account", (object?)snapshot.AccountId ?? DBNull.Value);
            command.Parameters.AddWithValue("$draft", (object?)draftId?.ToString() ?? DBNull.Value);
            command.Parameters.AddWithValue("$creation", (object?)creationId?.ToString() ?? DBNull.Value);
            command.Parameters.AddWithValue("$captured", Text(snapshot.CapturedAt));
            command.Parameters.AddWithValue("$imp", (object?)snapshot.Impressions ?? DBNull.Value);
            command.Parameters.AddWithValue("$views", (object?)snapshot.Views ?? DBNull.Value);
            command.Parameters.AddWithValue("$likes", (object?)snapshot.Likes ?? DBNull.Value);
            command.Parameters.AddWithValue("$collects", (object?)snapshot.Collects ?? DBNull.Value);
            command.Parameters.AddWithValue("$comments", (object?)snapshot.Comments ?? DBNull.Value);
            command.Parameters.AddWithValue("$shares", (object?)snapshot.Shares ?? DBNull.Value);
            command.Parameters.AddWithValue("$follows", (object?)snapshot.Follows ?? DBNull.Value);
            command.Parameters.AddWithValue("$completion", (object?)snapshot.CompletionRate ?? DBNull.Value);
            command.Parameters.AddWithValue("$title", (object?)snapshot.Title ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public IReadOnlyList<NoteMetricsSnapshot> ListNoteMetricsSnapshots(string platformId, Guid? draftId = null, Guid? creationId = null, string? accountId = null, DateTimeOffset? since = null, int limit = 100)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        var clauses = new List<string> { "platform_id=$platform" };
        command.Parameters.AddWithValue("$platform", platformId);
        if (draftId is { } d) { clauses.Add("draft_id=$draft"); command.Parameters.AddWithValue("$draft", d.ToString()); }
        if (creationId is { } c) { clauses.Add("creation_id=$creation"); command.Parameters.AddWithValue("$creation", c.ToString()); }
        if (!string.IsNullOrWhiteSpace(accountId)) { clauses.Add("account_id=$account"); command.Parameters.AddWithValue("$account", accountId); }
        if (since is { } s) { clauses.Add("captured_at >= $since"); command.Parameters.AddWithValue("$since", Text(s)); }
        command.CommandText = $"SELECT id,platform_id,note_id,account_id,draft_id,creation_id,captured_at,impressions,views,likes,collects,comments,shares,follows,completion_rate,title FROM note_metrics_snapshots WHERE {string.Join(" AND ", clauses)} ORDER BY captured_at DESC LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        using var reader = command.ExecuteReader();
        var result = new List<NoteMetricsSnapshot>();
        double? Num(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);
        while (reader.Read())
        {
            result.Add(new NoteMetricsSnapshot(
                ReadGuid(reader, 0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : ReadGuid(reader, 4),
                reader.IsDBNull(5) ? null : ReadGuid(reader, 5),
                Date(reader, 6), Num(7), Num(8), Num(9), Num(10), Num(11), Num(12), Num(13), Num(14),
                reader.IsDBNull(15) ? null : reader.GetString(15)));
        }
        return result;
    }

    public void CompletePublish(PublishCompletion completion)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE publish_tasks SET status=$status,adapter_state_json=$state,message=$message,commit_attempted=CASE WHEN $committed=1 OR commit_attempted=1 THEN 1 ELSE 0 END,updated_at=$now,published_url=COALESCE($url,published_url),platform_status=COALESCE($platformStatus,platform_status) WHERE id=$id;";
        command.Parameters.AddWithValue("$status", completion.Status.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$state", completion.AdapterStateJson);
        command.Parameters.AddWithValue("$message", (object?)completion.Message ?? DBNull.Value);
        command.Parameters.AddWithValue("$committed", completion.CommitAttempted ? 1 : 0);
        command.Parameters.AddWithValue("$now", Text(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$url", (object?)completion.PublishedUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$platformStatus", (object?)completion.PlatformStatus ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", completion.TaskId.ToString());
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("发布任务不存在");
        var draftId = GetDraftIdForTask(connection, transaction, completion.TaskId);
        var draftStatus = completion.Status switch
        {
            PublishRunStatus.Submitted => DraftStatus.Submitted,
            PublishRunStatus.RecordFailed => DraftStatus.NeedsHuman,
            _ => DraftStatus.Draft,
        };
        if (draftStatus == DraftStatus.Submitted)
        {
            using var updatePublished = connection.CreateCommand();
            updatePublished.Transaction = transaction;
            updatePublished.CommandText = """
                UPDATE platform_drafts SET status='submitted',updated_at=$now,
                    published_url=COALESCE($url,published_url),platform_content_id=COALESCE($extId,platform_content_id),published_at=COALESCE(published_at,$now)
                WHERE id=$draft;
                """;
            updatePublished.Parameters.AddWithValue("$now", Text(DateTimeOffset.UtcNow));
            updatePublished.Parameters.AddWithValue("$url", (object?)completion.PublishedUrl ?? DBNull.Value);
            updatePublished.Parameters.AddWithValue("$extId", (object?)completion.ExternalContentId ?? DBNull.Value);
            updatePublished.Parameters.AddWithValue("$draft", draftId.ToString());
            updatePublished.ExecuteNonQuery();
        }
        else
        {
            SetDraftStatus(connection, transaction, draftId, draftStatus);
        }
        foreach (var item in completion.Events)
        {
            using var audit = connection.CreateCommand();
            audit.Transaction = transaction;
            audit.CommandText = "INSERT OR IGNORE INTO audit_events(task_id,sequence,kind,detail_json,created_at) VALUES($task,$sequence,$kind,$detail,$created);";
            audit.Parameters.AddWithValue("$task", completion.TaskId.ToString());
            audit.Parameters.AddWithValue("$sequence", item.Sequence);
            audit.Parameters.AddWithValue("$kind", item.Kind);
            audit.Parameters.AddWithValue("$detail", item.DetailJson);
            audit.Parameters.AddWithValue("$created", Text(item.Timestamp));
            audit.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public PublishTask? GetPublishTask(Guid taskId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = TaskSelectColumns + " WHERE id=$id;";
        command.Parameters.AddWithValue("$id", taskId.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadTask(reader) : null;
    }

    public void UpdateRunningPublishTask(Guid taskId, string? adapterStateJson, string? message, bool commitAttempted, IReadOnlyList<AuditEventRecord> events)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE publish_tasks SET
                    status='running',
                    adapter_state_json=COALESCE($state,adapter_state_json),
                    message=COALESCE($msg,message),
                    commit_attempted=CASE WHEN $committed=1 THEN 1 ELSE commit_attempted END,
                    updated_at=$now
                WHERE id=$id AND status IN ('queued','running');
                """;
            update.Parameters.AddWithValue("$state", (object?)adapterStateJson ?? DBNull.Value);
            update.Parameters.AddWithValue("$msg", (object?)message ?? DBNull.Value);
            update.Parameters.AddWithValue("$committed", commitAttempted ? 1 : 0);
            update.Parameters.AddWithValue("$now", Text(DateTimeOffset.UtcNow));
            update.Parameters.AddWithValue("$id", taskId.ToString());
            update.ExecuteNonQuery();
        }
        foreach (var item in events)
        {
            using var audit = connection.CreateCommand();
            audit.Transaction = transaction;
            audit.CommandText = "INSERT OR IGNORE INTO audit_events(task_id,sequence,kind,detail_json,created_at) VALUES($task,$sequence,$kind,$detail,$created);";
            audit.Parameters.AddWithValue("$task", taskId.ToString());
            audit.Parameters.AddWithValue("$sequence", item.Sequence);
            audit.Parameters.AddWithValue("$kind", item.Kind);
            audit.Parameters.AddWithValue("$detail", item.DetailJson);
            audit.Parameters.AddWithValue("$created", Text(item.Timestamp));
            audit.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
        command.ExecuteNonQuery();
        return connection;
    }

    private static CreativeSession? GetSession(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id,title,created_at,updated_at FROM creative_sessions WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? new CreativeSession(ReadGuid(reader, 0), reader.GetString(1), Date(reader, 2), Date(reader, 3)) : null;
    }

    private static CreationDraft? GetDraftBySession(SqliteConnection connection, SqliteTransaction? transaction, Guid sessionId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = ActiveSessionDraftSql;
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        var id = command.ExecuteScalar()?.ToString();
        return id is null ? null : GetDraft(connection, transaction, System.Guid.Parse(id));
    }

    private static CreationDraft? GetDraft(SqliteConnection connection, SqliteTransaction? transaction, Guid draftId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT d.id,c.id,c.session_id,d.platform_id,c.revision,d.revision,d.title,d.body,d.tags_json,d.status,d.created_at,d.updated_at,
                   d.derived_from_draft_id,d.derived_base_snapshot_json,d.published_url,d.platform_content_id,d.published_at,d.platform_options_json
            FROM platform_drafts d JOIN creations c ON c.id=d.creation_id WHERE d.id=$id;
            """;
        command.Parameters.AddWithValue("$id", draftId.ToString());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var creationId = ReadGuid(reader, 1);
        var sessionId = ReadGuid(reader, 2);
        var platformId = reader.GetString(3);
        var creationRevision = reader.GetInt64(4);
        var revision = reader.GetInt64(5);
        var title = reader.GetString(6);
        var body = reader.GetString(7);
        var topics = JsonSerializer.Deserialize<string[]>(reader.GetString(8), JsonOptions) ?? [];
        var status = Enum.Parse<DraftStatus>(reader.GetString(9), true);
        var created = Date(reader, 10);
        var updated = Date(reader, 11);
        var derivedFrom = reader.IsDBNull(12) ? (Guid?)null : ReadGuid(reader, 12);
        var derivedBase = reader.IsDBNull(13) ? (DraftContent?)null : JsonSerializer.Deserialize<DraftContent>(reader.GetString(13), JsonOptions);
        var publishedUrl = reader.IsDBNull(14) ? null : reader.GetString(14);
        var platformContentId = reader.IsDBNull(15) ? null : reader.GetString(15);
        var publishedAt = reader.IsDBNull(16) ? (DateTimeOffset?)null : Date(reader, 16);
        var options = reader.IsDBNull(17) ? null : JsonSerializer.Deserialize<PlatformDraftOptions>(reader.GetString(17), JsonOptions);
        reader.Close();
        var assets = ReadAssetIds(connection, transaction, draftId);
        return new CreationDraft(draftId, creationId, sessionId, platformId, creationRevision, revision, new DraftContent(title, body, topics, assets, options), status, created, updated,
            derivedFrom, derivedBase, publishedUrl, platformContentId, publishedAt);
    }

    private static IReadOnlyList<Guid> ReadAssetIds(SqliteConnection connection, SqliteTransaction? transaction, Guid draftId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT asset_id FROM draft_assets WHERE draft_id=$id ORDER BY position;";
        command.Parameters.AddWithValue("$id", draftId.ToString());
        var ids = new List<Guid>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(ReadGuid(reader, 0));
        return ids;
    }

    private static PublishConfirmation? GetConfirmation(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id,draft_id,draft_revision,snapshot_json,target_fingerprint,target_name,account_id,status,created_at,resolved_at,batch_id FROM publish_confirmations WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var target = new PublishTarget(reader.GetString(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6));
        return new PublishConfirmation(
            ReadGuid(reader, 0), ReadGuid(reader, 1), reader.GetInt64(2),
            JsonSerializer.Deserialize<DraftContent>(reader.GetString(3), JsonOptions) ?? DraftContent.Empty,
            target, Enum.Parse<PublishConfirmationStatus>(reader.GetString(7), true), Date(reader, 8), reader.IsDBNull(9) ? null : Date(reader, 9),
            reader.IsDBNull(10) ? null : ReadGuid(reader, 10));
    }

    private static string SessionTitleFor(DraftContent content) =>
        content.Title.Length > 0 ? content.Title : DraftText.SessionTitle(content.Body);

    private static string ProvisionalTitle(DraftContent content)
    {
        if (content.Title.Length > 0) return content.Title;
        var firstLine = content.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? content.Body.Trim();
        if (firstLine.Length <= 20) return firstLine;
        var prefix = firstLine[..20];
        return char.IsHighSurrogate(prefix[^1]) ? prefix[..^1] : prefix;
    }

    private static void InsertCreationAndDraft(SqliteConnection connection, SqliteTransaction transaction, Guid creationId, Guid draftId, Guid sessionId, DraftContent content, DateTimeOffset now, string platformId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO creations(id,session_id,primary_draft_id,title,body,topics_json,revision,created_at,updated_at)
            VALUES($creation,$session,$draft,$title,$body,$topics,1,$now,$now);
            INSERT INTO platform_drafts(id,creation_id,platform_id,title,body,tags_json,revision,status,created_at,updated_at,platform_options_json)
            VALUES($draft,$creation,$platform,$title,$body,$topics,1,'draft',$now,$now,$options);
            """;
        command.Parameters.AddWithValue("$creation", creationId.ToString());
        command.Parameters.AddWithValue("$session", sessionId.ToString());
        command.Parameters.AddWithValue("$draft", draftId.ToString());
        command.Parameters.AddWithValue("$platform", platformId);
        command.Parameters.AddWithValue("$title", content.Title);
        command.Parameters.AddWithValue("$body", content.Body);
        command.Parameters.AddWithValue("$topics", Json(content.Topics));
        command.Parameters.AddWithValue("$options", content.Options is null ? DBNull.Value : Json(content.Options));
        command.Parameters.AddWithValue("$now", Text(now));
        command.ExecuteNonQuery();
    }

    private static void ReplaceAssets(SqliteConnection connection, SqliteTransaction transaction, Guid draftId, IReadOnlyList<Guid> assetIds)
    {
        EnsureAssetsExist(connection, transaction, assetIds);
        using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM draft_assets WHERE draft_id=$id;";
            delete.Parameters.AddWithValue("$id", draftId.ToString());
            delete.ExecuteNonQuery();
        }
        for (var index = 0; index < assetIds.Count; index++)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "INSERT INTO draft_assets(draft_id,asset_id,position) VALUES($draft,$asset,$position);";
            command.Parameters.AddWithValue("$draft", draftId.ToString());
            command.Parameters.AddWithValue("$asset", assetIds[index].ToString());
            command.Parameters.AddWithValue("$position", index);
            command.ExecuteNonQuery();
        }
    }

    private static void EnsureAssetsExist(SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<Guid> ids)
    {
        foreach (var id in ids)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT 1 FROM assets WHERE id=$id;";
            command.Parameters.AddWithValue("$id", id.ToString());
            if (command.ExecuteScalar() is null) throw new InvalidOperationException("素材不存在或已被移除");
        }
    }

    private static void InsertRevision(SqliteConnection connection, SqliteTransaction transaction, Guid draftId, long baseRevision, long resultRevision, DraftChangeKind kind, string summary, DraftContent before, DraftContent after, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO draft_revisions(id,draft_id,base_revision,result_revision,kind,summary,before_json,after_json,created_at)
            VALUES($id,$draft,$base,$result,$kind,$summary,$before,$after,$created);
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
        command.Parameters.AddWithValue("$draft", draftId.ToString());
        command.Parameters.AddWithValue("$base", baseRevision);
        command.Parameters.AddWithValue("$result", resultRevision);
        command.Parameters.AddWithValue("$kind", kind.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$summary", summary);
        command.Parameters.AddWithValue("$before", Json(before));
        command.Parameters.AddWithValue("$after", Json(after));
        command.Parameters.AddWithValue("$created", Text(now));
        command.ExecuteNonQuery();
    }

    private static void TouchSession(SqliteConnection connection, SqliteTransaction transaction, Guid sessionId, string title, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE creative_sessions SET title=CASE WHEN title_customized=1 THEN title WHEN $title<>'' THEN $title ELSE title END,updated_at=$now WHERE id=$id;";
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$now", Text(now));
        command.Parameters.AddWithValue("$id", sessionId.ToString());
        command.ExecuteNonQuery();
    }

    private static long NextSequence(SqliteConnection connection, SqliteTransaction transaction, Guid sessionId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE(MAX(sequence)+1,1) FROM messages WHERE session_id=$id;";
        command.Parameters.AddWithValue("$id", sessionId.ToString());
        return (long)(command.ExecuteScalar() ?? 1L);
    }

    private static Guid GetDraftIdForTask(SqliteConnection connection, SqliteTransaction transaction, Guid taskId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT draft_id FROM publish_tasks WHERE id=$id;";
        command.Parameters.AddWithValue("$id", taskId.ToString());
        return System.Guid.Parse(command.ExecuteScalar()?.ToString() ?? throw new InvalidOperationException("发布任务不存在"));
    }

    private static void SetDraftStatus(SqliteConnection connection, SqliteTransaction transaction, Guid draftId, DraftStatus status)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE platform_drafts SET status=$status,updated_at=$now WHERE id=$id;";
        command.Parameters.AddWithValue("$status", status.ToString().ToLowerInvariant());
        command.Parameters.AddWithValue("$now", Text(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", draftId.ToString());
        command.ExecuteNonQuery();
    }

    private static void ExpireConfirmation(SqliteConnection connection, SqliteTransaction transaction, Guid id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE publish_confirmations SET status='expired',resolved_at=$now WHERE id=$id;";
        command.Parameters.AddWithValue("$now", Text(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$id", id.ToString());
        command.ExecuteNonQuery();
    }

    private static void EnsureEditable(CreationDraft draft, long expectedRevision)
    {
        if (draft.Status != DraftStatus.Draft) throw new DraftLockedException();
        if (draft.Revision != expectedRevision) throw new RevisionConflictException(draft.Revision);
    }

    private static ChatMessage ReadMessage(SqliteDataReader reader) => new(
        ReadGuid(reader, 0), ReadGuid(reader, 1), reader.GetInt64(2), Enum.Parse<ChatRole>(reader.GetString(3), true),
        reader.GetString(4), reader.GetString(5), Enum.Parse<MessageStatus>(reader.GetString(6), true), Date(reader, 7));

    private static DraftRevision ReadRevision(SqliteDataReader reader) => new(
        ReadGuid(reader, 0), ReadGuid(reader, 1), reader.GetInt64(2), reader.GetInt64(3), Enum.Parse<DraftChangeKind>(reader.GetString(4), true), reader.GetString(5),
        JsonSerializer.Deserialize<DraftContent>(reader.GetString(6), JsonOptions) ?? DraftContent.Empty,
        JsonSerializer.Deserialize<DraftContent>(reader.GetString(7), JsonOptions) ?? DraftContent.Empty, Date(reader, 8));

    private const string TaskSelectColumns = "SELECT id,draft_id,confirmation_id,platform_id,status,adapter_state_json,message,commit_attempted,created_at,updated_at,batch_id,batch_ordinal,published_url,platform_status FROM publish_tasks";

    private static PublishTask ReadTask(SqliteDataReader reader, int batchIdIndex = 10, int batchOrdinalIndex = 11, int publishedUrlIndex = 12, int platformStatusIndex = 13) => new(
        ReadGuid(reader, 0), ReadGuid(reader, 1), ReadGuid(reader, 2), reader.GetString(3), Enum.Parse<PublishRunStatus>(reader.GetString(4), true),
        reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt64(7) != 0, Date(reader, 8), Date(reader, 9),
        reader.IsDBNull(batchIdIndex) ? null : ReadGuid(reader, batchIdIndex), reader.GetInt32(batchOrdinalIndex),
        reader.IsDBNull(publishedUrlIndex) ? null : reader.GetString(publishedUrlIndex),
        reader.IsDBNull(platformStatusIndex) ? null : reader.GetString(platformStatusIndex));

    private static PublishTaskOverview ReadOverview(SqliteDataReader reader)
    {
        var target = new PublishTarget(reader.GetString(15), reader.GetString(16), reader.IsDBNull(17) ? null : reader.GetString(17));
        var confirmation = new PublishConfirmation(
            ReadGuid(reader, 11), ReadGuid(reader, 12), reader.GetInt64(13),
            JsonSerializer.Deserialize<DraftContent>(reader.GetString(14), JsonOptions) ?? DraftContent.Empty,
            target, Enum.Parse<PublishConfirmationStatus>(reader.GetString(18), true), Date(reader, 19), reader.IsDBNull(20) ? null : Date(reader, 20));
        return new PublishTaskOverview(ReadTask(reader, 21, 22, 23, 24), ReadGuid(reader, 10), confirmation);
    }

    private static string Text(DateTimeOffset value) => value.ToUniversalTime().ToString("O");
    private static DateTimeOffset Date(SqliteDataReader reader, int ordinal) => DateTimeOffset.Parse(reader.GetString(ordinal), null, System.Globalization.DateTimeStyles.RoundtripKind);
    private static Guid ReadGuid(SqliteDataReader reader, int ordinal) => System.Guid.Parse(reader.GetString(ordinal));
    private static string Json<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private const string OverviewSelect = """
        SELECT t.id,t.draft_id,t.confirmation_id,t.platform_id,t.status,t.adapter_state_json,t.message,t.commit_attempted,t.created_at,t.updated_at,
               c.session_id,
               p.id,p.draft_id,p.draft_revision,p.snapshot_json,p.target_fingerprint,p.target_name,p.account_id,p.status,p.created_at,p.resolved_at,
               t.batch_id,t.batch_ordinal,t.published_url,t.platform_status
        FROM publish_tasks t
        JOIN publish_confirmations p ON p.id=t.confirmation_id
        JOIN platform_drafts d ON d.id=t.draft_id
        JOIN creations c ON c.id=d.creation_id
        """;

    private const string ActiveSessionDraftSql = """
        SELECT d.id FROM platform_drafts d JOIN creations c ON c.id=d.creation_id
        WHERE c.id=(SELECT c2.id FROM creations c2 WHERE c2.session_id=$session ORDER BY c2.updated_at DESC, c2.rowid DESC LIMIT 1)
          AND d.id=COALESCE((SELECT d1.id FROM platform_drafts d1 WHERE d1.id=c.primary_draft_id AND d1.creation_id=c.id), (SELECT d3.id FROM platform_drafts d3 WHERE d3.creation_id=c.id ORDER BY d3.created_at, d3.rowid LIMIT 1))
        LIMIT 1;
        """;

    private static void MigrateLegacyDraftTablesIfNeeded(SqliteConnection connection)
    {
        if (HasColumn(connection, "creations", "primary_draft_id") && HasColumn(connection, "platform_drafts", "derived_from_draft_id")
            && !HasSingleColumnUniqueIndex(connection, "creations", "session_id") && !HasSingleColumnUniqueIndex(connection, "platform_drafts", "creation_id"))
        {
            return;
        }

        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys=OFF;";
            pragma.ExecuteNonQuery();
        }
        try
        {
            using (var transaction = connection.BeginTransaction())
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    CREATE TABLE creations_new(
                        id TEXT PRIMARY KEY,session_id TEXT NOT NULL REFERENCES creative_sessions(id) ON DELETE CASCADE,primary_draft_id TEXT,
                        title TEXT NOT NULL,body TEXT NOT NULL,topics_json TEXT NOT NULL,revision INTEGER NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL);
                    CREATE TABLE platform_drafts_new(
                        id TEXT PRIMARY KEY,creation_id TEXT NOT NULL REFERENCES creations(id) ON DELETE CASCADE,
                        platform_id TEXT NOT NULL,title TEXT NOT NULL,body TEXT NOT NULL,tags_json TEXT NOT NULL,revision INTEGER NOT NULL,
                        status TEXT NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL,
                        derived_from_draft_id TEXT,derived_base_snapshot_json TEXT,published_url TEXT,platform_content_id TEXT,published_at TEXT,
                        UNIQUE(creation_id,platform_id));
                    INSERT INTO creations_new(id,session_id,primary_draft_id,title,body,topics_json,revision,created_at,updated_at)
                    SELECT c.id,c.session_id,(SELECT d.id FROM platform_drafts d WHERE d.creation_id=c.id ORDER BY d.created_at,d.rowid LIMIT 1),c.title,c.body,c.topics_json,c.revision,c.created_at,c.updated_at
                    FROM creations c;
                    INSERT INTO platform_drafts_new(id,creation_id,platform_id,title,body,tags_json,revision,status,created_at,updated_at)
                    SELECT id,creation_id,platform_id,title,body,tags_json,revision,status,created_at,updated_at FROM platform_drafts;
                    DROP TABLE platform_drafts;
                    DROP TABLE creations;
                    ALTER TABLE creations_new RENAME TO creations;
                    ALTER TABLE platform_drafts_new RENAME TO platform_drafts;
                    CREATE UNIQUE INDEX IF NOT EXISTS ux_platform_drafts_creation_platform ON platform_drafts(creation_id,platform_id);
                    """;
                command.ExecuteNonQuery();
                transaction.Commit();
            }
        }
        finally
        {
            using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA foreign_keys=ON;";
            pragma.ExecuteNonQuery();
        }
        using var check = connection.CreateCommand();
        check.CommandText = "PRAGMA foreign_key_check;";
        using (var reader = check.ExecuteReader())
        {
            if (reader.Read()) throw new InvalidDataException($"多平台数据库迁移后外键校验失败：{reader.GetString(0)}");
        }
    }

    private static bool HasColumn(SqliteConnection connection, string table, string column)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool HasSingleColumnUniqueIndex(SqliteConnection connection, string table, string column)
    {
        var indexes = new List<(string Name, bool Unique)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"PRAGMA index_list({table});";
            using var reader = command.ExecuteReader();
            while (reader.Read()) indexes.Add((reader.GetString(1), reader.GetInt32(2) != 0));
        }
        foreach (var (name, unique) in indexes)
        {
            if (!unique) continue;
            using var info = connection.CreateCommand();
            info.CommandText = $"PRAGMA index_info({name});";
            using var reader = info.ExecuteReader();
            var columns = new List<string>();
            while (reader.Read()) columns.Add(reader.GetString(2));
            if (columns.Count == 1 && string.Equals(columns[0], column, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS creative_sessions(
            id TEXT PRIMARY KEY,title TEXT NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS messages(
            id TEXT PRIMARY KEY,session_id TEXT NOT NULL REFERENCES creative_sessions(id) ON DELETE CASCADE,
            sequence INTEGER NOT NULL,role TEXT NOT NULL,content TEXT NOT NULL,content_json TEXT NOT NULL,status TEXT NOT NULL,created_at TEXT NOT NULL,
            UNIQUE(session_id,sequence));
        CREATE TABLE IF NOT EXISTS creations(
            id TEXT PRIMARY KEY,session_id TEXT NOT NULL REFERENCES creative_sessions(id) ON DELETE CASCADE,primary_draft_id TEXT,
            title TEXT NOT NULL,body TEXT NOT NULL,topics_json TEXT NOT NULL,revision INTEGER NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS platform_drafts(
            id TEXT PRIMARY KEY,creation_id TEXT NOT NULL REFERENCES creations(id) ON DELETE CASCADE,
            platform_id TEXT NOT NULL,title TEXT NOT NULL,body TEXT NOT NULL,tags_json TEXT NOT NULL,revision INTEGER NOT NULL,
            status TEXT NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL,
            derived_from_draft_id TEXT,derived_base_snapshot_json TEXT,published_url TEXT,platform_content_id TEXT,published_at TEXT,
            platform_options_json TEXT,UNIQUE(creation_id,platform_id));
        CREATE TABLE IF NOT EXISTS assets(
            id TEXT PRIMARY KEY,path TEXT NOT NULL,original_name TEXT NOT NULL,media_type TEXT NOT NULL,byte_length INTEGER NOT NULL,created_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS draft_assets(
            draft_id TEXT NOT NULL REFERENCES platform_drafts(id) ON DELETE CASCADE,
            asset_id TEXT NOT NULL REFERENCES assets(id),position INTEGER NOT NULL,PRIMARY KEY(draft_id,asset_id));
        CREATE TABLE IF NOT EXISTS draft_revisions(
            id TEXT PRIMARY KEY,draft_id TEXT NOT NULL REFERENCES platform_drafts(id) ON DELETE CASCADE,
            base_revision INTEGER NOT NULL,result_revision INTEGER NOT NULL,kind TEXT NOT NULL,summary TEXT NOT NULL,
            before_json TEXT NOT NULL,after_json TEXT NOT NULL,created_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS publish_confirmations(
            id TEXT PRIMARY KEY,draft_id TEXT NOT NULL REFERENCES platform_drafts(id) ON DELETE CASCADE,
            draft_revision INTEGER NOT NULL,snapshot_json TEXT NOT NULL,target_fingerprint TEXT NOT NULL,target_name TEXT NOT NULL,
            account_id TEXT,status TEXT NOT NULL,created_at TEXT NOT NULL,resolved_at TEXT);
        CREATE TABLE IF NOT EXISTS publish_tasks(
            id TEXT PRIMARY KEY,draft_id TEXT NOT NULL REFERENCES platform_drafts(id) ON DELETE CASCADE,
            confirmation_id TEXT NOT NULL REFERENCES publish_confirmations(id),platform_id TEXT NOT NULL,status TEXT NOT NULL,
            adapter_state_json TEXT NOT NULL,message TEXT,commit_attempted INTEGER NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL,published_url TEXT);
        CREATE TABLE IF NOT EXISTS publish_batches(
            id TEXT PRIMARY KEY,creation_id TEXT NOT NULL,status TEXT NOT NULL,total_count INTEGER NOT NULL,
            succeeded_count INTEGER NOT NULL,created_at TEXT NOT NULL,started_at TEXT,finished_at TEXT);
        CREATE TABLE IF NOT EXISTS audit_events(
            task_id TEXT NOT NULL REFERENCES publish_tasks(id) ON DELETE CASCADE,sequence INTEGER NOT NULL,kind TEXT NOT NULL,
            detail_json TEXT NOT NULL,created_at TEXT NOT NULL,PRIMARY KEY(task_id,sequence));
        CREATE INDEX IF NOT EXISTS idx_messages_session ON messages(session_id,sequence);
        CREATE INDEX IF NOT EXISTS idx_confirmations_draft ON publish_confirmations(draft_id,status);
        CREATE INDEX IF NOT EXISTS idx_tasks_created ON publish_tasks(created_at DESC);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_platform_drafts_creation_platform ON platform_drafts(creation_id,platform_id);
        """;
}
