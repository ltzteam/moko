using Microsoft.Data.Sqlite;
using Moko.Domain;
using Moko.Infrastructure;
using Xunit;

namespace Moko.Tests;

public sealed class MultiPlatformStoreTests
{
    [Fact]
    public void Legacy_single_platform_database_migrates_without_losing_data_and_allows_variants()
    {
        var dir = Path.Combine(Path.GetTempPath(), "moko-legacy-mig-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "moko.sqlite3");
        try
        {
            var sessionId = Guid.NewGuid();
            var creationId = Guid.NewGuid();
            var draftId = Guid.NewGuid();
            var assetId = Guid.NewGuid();
            var confirmationId = Guid.NewGuid();
            var taskId = Guid.NewGuid();
            using (var connection = new SqliteConnection($"Data Source={dbPath}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                var now = "2026-01-01T00:00:00.0000000Z";
                command.CommandText = LegacySchema + "\n" +
                    $"INSERT INTO creative_sessions(id,title,created_at,updated_at) VALUES('{sessionId}','旧创作','{now}','{now}');" +
                    $"INSERT INTO creations(id,session_id,title,body,topics_json,revision,created_at,updated_at) VALUES('{creationId}','{sessionId}','旧标题','旧正文','[\"咖啡\"]',3,'{now}','{now}');" +
                    $"INSERT INTO platform_drafts(id,creation_id,platform_id,title,body,tags_json,revision,status,created_at,updated_at) VALUES('{draftId}','{creationId}','xiaohongshu','旧标题','旧正文','[\"咖啡\"]',3,'submitted','{now}','{now}');" +
                    $"INSERT INTO assets(id,path,original_name,media_type,byte_length,created_at) VALUES('{assetId}','/tmp/a.png','a.png','image/png',10,'{now}');" +
                    $"INSERT INTO draft_assets(draft_id,asset_id,position) VALUES('{draftId}','{assetId}',0);" +
                    $"INSERT INTO publish_confirmations(id,draft_id,draft_revision,snapshot_json,target_fingerprint,target_name,account_id,status,created_at,resolved_at) VALUES('{confirmationId}','{draftId}',3,'{{\"title\":\"旧标题\",\"body\":\"旧正文\",\"topics\":[\"咖啡\"],\"asset_ids\":[]}}','fp','name',NULL,'accepted','{now}',NULL);" +
                    $"INSERT INTO publish_tasks(id,draft_id,confirmation_id,platform_id,status,adapter_state_json,message,commit_attempted,created_at,updated_at) VALUES('{taskId}','{draftId}','{confirmationId}','xiaohongshu','submitted','{{}}',NULL,1,'{now}','{now}');";
                command.ExecuteNonQuery();
            }

            var store = new SqliteMokoStore(dbPath);
            var loaded = store.GetDraft(draftId)!;
            Assert.Equal("旧标题", loaded.Content.Title);
            Assert.Equal(3, loaded.Revision);
            Assert.Equal(DraftStatus.Submitted, loaded.Status);
            Assert.Equal([assetId], loaded.Content.AssetIds);
            Assert.Equal(creationId, loaded.CreationId);
            Assert.Equal(draftId, store.GetPrimaryDraftId(creationId));

            // 原已提交版本保持锁定，但在同一 Creation 下可加 Twitter 版本
            Assert.Throws<DraftLockedException>(() => store.UpdateDraft(draftId, 3, loaded.Content with { Body = "改" }, DraftChangeKind.Manual, "x", false));
            var variant = store.CreateVariant(creationId, new DraftContent("", "推文内容", ["咖啡"], [assetId]), PlatformIds.Twitter, draftId, loaded.Content);
            Assert.Equal(creationId, variant.CreationId);
            Assert.Equal(sessionId, variant.SessionId);
            Assert.Equal(draftId, variant.DerivedFromDraftId);
            Assert.NotNull(variant.DerivedBaseSnapshot);
            Assert.Equal("旧标题", variant.DerivedBaseSnapshot!.Title);
            Assert.Equal([assetId], variant.Content.AssetIds);

            Assert.Equal(2, store.ListDraftsByCreation(creationId).Count);
            Assert.Equal(2, store.ListDraftsBySession(sessionId).Count);
            Assert.Throws<InvalidOperationException>(() => store.CreateVariant(creationId, TestData.Content(), PlatformIds.Twitter));

            // 同一会话允许再建独立的新作品
            var secondWork = store.CreateDraft(sessionId, TestData.Content("第二篇", "另一篇正文"), PlatformIds.Xiaohongshu);
            Assert.NotEqual(creationId, secondWork.CreationId);
            Assert.Equal(3, store.ListDraftsBySession(sessionId).Count);

            // 重开数据库后迁移与数据稳定
            var reopened = new SqliteMokoStore(dbPath);
            Assert.Equal(3, reopened.ListDraftsBySession(sessionId).Count);
            Assert.Equal([assetId], reopened.GetDraft(variant.Id)!.Content.AssetIds);
            Assert.Single(reopened.ListPublishTasks(10));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void GetDraftBySession_returns_primary_draft_of_active_creation()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("会话");
        var first = fixture.Store.CreateDraft(session.Id, TestData.Content("第一篇", "正文一"), PlatformIds.Xiaohongshu);
        var twVariant = fixture.Store.CreateVariant(first.CreationId, TestData.Content("", "第一篇的推文"), PlatformIds.Twitter);
        Assert.Equal(first.Id, fixture.Store.GetDraftBySession(session.Id)!.Id);
        Assert.Equal(first.CreationId, fixture.Store.GetActiveCreationId(session.Id));

        var second = fixture.Store.CreateDraft(session.Id, TestData.Content("第二篇", "正文二"), PlatformIds.Twitter);
        Assert.Equal(second.CreationId, fixture.Store.GetActiveCreationId(session.Id));
        Assert.Equal(second.Id, fixture.Store.GetDraftBySession(session.Id)!.Id);
        Assert.Equal(3, fixture.Store.ListDraftsBySession(session.Id).Count);
        Assert.Equal(2, fixture.Store.ListDraftsByCreation(first.CreationId).Count);
        Assert.NotNull(twVariant);
    }

    private const string LegacySchema = """
        CREATE TABLE creative_sessions(id TEXT PRIMARY KEY,title TEXT NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL);
        CREATE TABLE messages(id TEXT PRIMARY KEY,session_id TEXT NOT NULL REFERENCES creative_sessions(id) ON DELETE CASCADE,sequence INTEGER NOT NULL,role TEXT NOT NULL,content TEXT NOT NULL,content_json TEXT NOT NULL,status TEXT NOT NULL,created_at TEXT NOT NULL,UNIQUE(session_id,sequence));
        CREATE TABLE creations(id TEXT PRIMARY KEY,session_id TEXT NOT NULL UNIQUE REFERENCES creative_sessions(id) ON DELETE CASCADE,title TEXT NOT NULL,body TEXT NOT NULL,topics_json TEXT NOT NULL,revision INTEGER NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL);
        CREATE TABLE platform_drafts(id TEXT PRIMARY KEY,creation_id TEXT NOT NULL UNIQUE REFERENCES creations(id) ON DELETE CASCADE,platform_id TEXT NOT NULL,title TEXT NOT NULL,body TEXT NOT NULL,tags_json TEXT NOT NULL,revision INTEGER NOT NULL,status TEXT NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL);
        CREATE TABLE assets(id TEXT PRIMARY KEY,path TEXT NOT NULL,original_name TEXT NOT NULL,media_type TEXT NOT NULL,byte_length INTEGER NOT NULL,created_at TEXT NOT NULL);
        CREATE TABLE draft_assets(draft_id TEXT NOT NULL REFERENCES platform_drafts(id) ON DELETE CASCADE,asset_id TEXT NOT NULL REFERENCES assets(id),position INTEGER NOT NULL,PRIMARY KEY(draft_id,asset_id));
        CREATE TABLE draft_revisions(id TEXT PRIMARY KEY,draft_id TEXT NOT NULL REFERENCES platform_drafts(id) ON DELETE CASCADE,base_revision INTEGER NOT NULL,result_revision INTEGER NOT NULL,kind TEXT NOT NULL,summary TEXT NOT NULL,before_json TEXT NOT NULL,after_json TEXT NOT NULL,created_at TEXT NOT NULL);
        CREATE TABLE publish_confirmations(id TEXT PRIMARY KEY,draft_id TEXT NOT NULL REFERENCES platform_drafts(id) ON DELETE CASCADE,draft_revision INTEGER NOT NULL,snapshot_json TEXT NOT NULL,target_fingerprint TEXT NOT NULL,target_name TEXT NOT NULL,account_id TEXT,status TEXT NOT NULL,created_at TEXT NOT NULL,resolved_at TEXT);
        CREATE TABLE publish_tasks(id TEXT PRIMARY KEY,draft_id TEXT NOT NULL REFERENCES platform_drafts(id) ON DELETE CASCADE,confirmation_id TEXT NOT NULL REFERENCES publish_confirmations(id),platform_id TEXT NOT NULL,status TEXT NOT NULL,adapter_state_json TEXT NOT NULL,message TEXT,commit_attempted INTEGER NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL);
        CREATE TABLE audit_events(task_id TEXT NOT NULL REFERENCES publish_tasks(id) ON DELETE CASCADE,sequence INTEGER NOT NULL,kind TEXT NOT NULL,detail_json TEXT NOT NULL,created_at TEXT NOT NULL,PRIMARY KEY(task_id,sequence));
        """;
}
