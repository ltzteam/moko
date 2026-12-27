using Moko.Application;
using Moko.Application.DevProbe;
using Moko.Desktop.Services;
using Xunit;

namespace Moko.Tests;

public sealed class XiaohongshuPublicLiveSampleTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Makefile"))) return dir.FullName;
            dir = dir.Parent!;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录 Makefile");
    }

    private static Task<PlatformScenarioSample> Load(string name) =>
        PlatformScenarioSample.LoadAsync(Path.Combine(RepoRoot(), "fixtures", "captures", "xiaohongshu", name + ".json"));

    [Fact]
    public async Task Public_live_samples_replay_offline_successfully()
    {
        var registry = PlatformCatalog.CreateRegistry();
        foreach (var name in new[] { "live_explore_home", "live_search_result", "live_public_note_detail", "search_sort_general_live" })
        {
            var sample = await Load(name);
            var report = PlatformScenarioReplay.Run(registry, sample);
            Assert.True(report.Ok, string.Join("; ", report.Checks.Where(c => !c.Ok).Select(c => $"{c.Name}: {c.Expected} vs {c.Actual}")));
        }
    }

    [Fact]
    public async Task Real_explore_and_search_samples_parse_cards_with_unique_note_ids_and_own_links()
    {
        var home = await Load("live_explore_home");
        var homeCards = PublicNoteCardParser.ParseCards(home.Observation);
        Assert.True(homeCards.Count >= 25, $"首页卡片解析数量异常：{homeCards.Count}");
        Assert.All(homeCards, c =>
        {
            Assert.Equal(24, c.NoteId.Length);
            Assert.Contains(c.NoteId, c.CardHref, StringComparison.Ordinal);
        });
        Assert.Equal(homeCards.Count, homeCards.Select(c => c.NoteId).Distinct().Count());

        var search = await Load("live_search_result");
        var searchCards = PublicNoteCardParser.ParseCards(search.Observation);
        Assert.True(searchCards.Count >= 20, $"搜索页卡片解析数量异常：{searchCards.Count}");
        Assert.True(searchCards.Count(c => c.Title.Length > 0) >= 20);
        Assert.All(searchCards, c =>
        {
            Assert.Equal(24, c.NoteId.Length);
            Assert.Contains(c.NoteId, c.CardHref, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Real_detail_sample_parses_scoped_detail_and_exact_19_comment_tree()
    {
        var sample = await Load("live_public_note_detail");
        var detail = PublicNoteParser.Parse(sample.Observation)!;
        Assert.NotNull(detail);
        Assert.Equal("6b0fd40b000000003201d55d", detail.NoteId);
        Assert.Equal("袁咏仪：不要给我送便宜货！", detail.Title);
        Assert.True(detail.Body.Length > 20);
        Assert.Equal("图图", detail.AuthorName);
        Assert.Equal("6561add0000000000802c0cd", detail.AccountId);
        Assert.False(detail.IsLiked);
        Assert.False(detail.IsCollected);
        Assert.True(detail.LikeCount > 0);

        var comments = PublicNoteCommentParser.Parse(sample.Observation, 100);
        Assert.False(comments.PartialParse);
        Assert.Equal(19, comments.LoadedCount);
        Assert.True(comments.Threads.Count > 0);
        Assert.Equal(19, comments.Threads.Sum(t => 1 + t.Replies.Count));
        Assert.True(comments.HasMoreExpandable);
        foreach (var thread in comments.Threads)
        {
            Assert.False(string.IsNullOrWhiteSpace(thread.CommentId));
            Assert.False(string.IsNullOrWhiteSpace(thread.Body));
            Assert.False(string.IsNullOrWhiteSpace(thread.Author));
            foreach (var reply in thread.Replies)
            {
                Assert.Equal(thread.CommentId, reply.ParentCommentId);
                Assert.False(string.IsNullOrWhiteSpace(reply.Body));
            }
        }
    }
}
