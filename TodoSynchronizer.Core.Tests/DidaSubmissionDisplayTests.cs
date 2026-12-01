using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using TodoSynchronizer.Core.Config;
using TodoSynchronizer.Core.Helpers;
using TodoSynchronizer.Core.Models.CanvasModels;
using TodoSynchronizer.Core.Models.DidaModels;
using TodoSynchronizer.Core.Services;
using TodoSynchronizer.Core.Yaml;
using Xunit;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using Entry = TodoSynchronizer.Core.Services.DidaSubmissionDisplayHelper.Entry;

namespace TodoSynchronizer.Core.Tests
{
    public class DidaSubmissionDisplayTests
    {
        private static List<Entry> Scores(string grade = "80") => new()
        {
            new Entry("已提交（提交时间：2026-01-01 10:00:00）", true),
            new Entry($"已评分：{grade}/100", true)
        };

        private static List<Entry> Comments() => new() { new Entry("老师 评论：很好\n继续努力", true) };

        private static bool Apply(DidaTask task, DidaSubmissionDisplay mode, List<Entry> entries,
            List<Entry> comments, bool assignment)
        {
            return DidaSubmissionDisplayHelper.Apply(task, (mode, mode, mode),
                assignment ? entries.Take(1).ToList() : entries,
                assignment ? entries.Skip(1).ToList() : new List<Entry>(), comments,
                assignment ? null : entries);
        }

        [Fact]
        public void BulletListMigratesLegacyItemsAndIsIdempotent()
        {
            var task = new DidaTask
            {
                Kind = "CHECKLIST",
                Desc = "作业内容\nTodoSync: https://canvas.example/1",
                Items = new List<DidaCheckItem>
                {
                    new() { Title = "已提交（提交时间：2025-01-01 10:00:00）" },
                    new() { Title = "已评分：70/100（评分时间：2025-01-01 11:00:00）" },
                    new() { Title = "老师 评论：很好\n继续努力" },
                    new() { Title = "用户的清单项" }
                }
            };

            Assert.True(Apply(task, DidaSubmissionDisplay.BulletList, Scores(), Comments(), true));
            Assert.Equal("用户的清单项", Assert.Single(task.Items).Title);
            Assert.Contains("- 已评分：80/100", task.Desc);
            Assert.Contains("- 老师 评论：很好\n  继续努力", task.Desc);
            Assert.EndsWith("TodoSync: https://canvas.example/1", task.Desc);
            Assert.False(Apply(task, DidaSubmissionDisplay.BulletList, Scores(), Comments(), true));

            Assert.True(Apply(task, DidaSubmissionDisplay.BulletList, Scores("90"), Comments(), true));
            Assert.Contains("- 已评分：90/100", task.Desc);
            Assert.DoesNotContain("- 已评分：80/100", task.Desc);
        }

        [Fact]
        public void SwitchingModesPreservesUserItemsAndContent()
        {
            var task = new DidaTask { Content = "原始内容", Items = new List<DidaCheckItem> { new() { Title = "个人事项" } } };
            Assert.True(Apply(task, DidaSubmissionDisplay.Checklist, Scores(), Comments(), true));
            Assert.Equal(4, task.Items.Count);
            Assert.True(Apply(task, DidaSubmissionDisplay.BulletList, Scores(), Comments(), true));
            Assert.Equal("个人事项", Assert.Single(task.Items).Title);
            Assert.Contains("- 已评分：80/100", task.Content);
            Assert.True(Apply(task, DidaSubmissionDisplay.None, Scores(), Comments(), true));
            Assert.Equal("原始内容", task.Content);
            Assert.Equal("个人事项", Assert.Single(task.Items).Title);
            Assert.False(Apply(task, DidaSubmissionDisplay.None, Scores(), Comments(), true));
        }

        [Fact]
        public void CanvasContentUpdatePreservesManagedSections()
        {
            var task = new DidaTask { Content = "旧内容" };
            Apply(task, DidaSubmissionDisplay.BulletList, Scores(), Comments(), true);
            var updated = DidaSubmissionDisplayHelper.MergeCanvasContent(task.Content, "新内容");
            Assert.Equal("新内容", DidaSubmissionDisplayHelper.CanvasContent(updated));
            Assert.Contains("- 已评分：80/100", updated);
            Assert.Contains("- 老师 评论：", updated);
        }

        [Fact]
        public void DisabledCommentUpdateLeavesExistingCommentSectionAlone()
        {
            var task = new DidaTask { Content = "内容" };
            Apply(task, DidaSubmissionDisplay.BulletList, Scores(), Comments(), true);
            Apply(task, DidaSubmissionDisplay.None, Scores(), null, true);
            Assert.DoesNotContain("已评分", task.Content);
            Assert.Contains("老师 评论", task.Content);
        }

        [Fact]
        public void QuizMigrationOnlyRemovesIdenticalLegacyItems()
        {
            var task = new DidaTask { Items = new List<DidaCheckItem>
            {
                new() { Title = "尝试 1：80/100（提交时间：2026-01-01 10:00:00）" },
                new() { Title = "用户的清单项" }
            } };
            var entries = new List<Entry> { new(task.Items[0].Title, true) };
            Apply(task, DidaSubmissionDisplay.BulletList, entries, null, false);
            Assert.Equal("用户的清单项", Assert.Single(task.Items).Title);
            Assert.Contains(entries[0].Text, task.Content);
        }

        [Fact]
        public void MissingGradeTimeDoesNotPreventScoreDisplay()
        {
            var text = CanvasStringTemplateHelper.GetGradeDesc(new Assignment { PointsPossible = 100 },
                new AssignmentSubmission { Grade = "90", GradedAt = null });
            Assert.Equal("已评分：90/100", text);
            Assert.Equal("已评分：0/100", CanvasStringTemplateHelper.GetGradeDesc(
                new Assignment { PointsPossible = 100 }, new AssignmentSubmission { Score = 0 }));
        }

        [Fact]
        public void BrokenManagedSectionFailsRatherThanOverwritingContent()
        {
            var task = new DidaTask { Content = "内容\n<!-- TodoSync: submissions -->" };
            Assert.Throws<InvalidOperationException>(() =>
                Apply(task, DidaSubmissionDisplay.None, Scores(), Comments(), true));
            Assert.EndsWith("<!-- TodoSync: submissions -->", task.Content);
        }

        [Fact]
        public void MarkersInCommentsAreNotTreatedAsSectionBoundaries()
        {
            var task = new DidaTask { Content = "内容" };
            var comments = new List<Entry> { new("老师 评论：<!-- TodoSync: submissions -->", true) };
            Assert.True(Apply(task, DidaSubmissionDisplay.BulletList, Scores(), comments, true));
            Assert.False(Apply(task, DidaSubmissionDisplay.BulletList, Scores(), comments, true));
        }

        [Fact]
        public void ConfigurationDefaultsAndDisplayValuesDeserialize()
        {
            var parser = new DeserializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .WithTypeInspector(n => new IgnoreCaseTypeInspector(n))
                .IgnoreUnmatchedProperties().Build();
            var config = parser.Deserialize<SyncConfig>("AssignmentConfig:\n  DidaSubmissionDisplay: Checklist\n  DidaGradeDisplay: BulletList\n  DidaCommentDisplay: None\nQuizConfig:\n  DidaSubmissionDisplay: None\n");
            Assert.Equal(DidaSubmissionDisplay.Checklist, config.AssignmentConfig.DidaSubmissionDisplay);
            Assert.Equal(DidaSubmissionDisplay.BulletList, config.AssignmentConfig.DidaGradeDisplay);
            Assert.Equal(DidaSubmissionDisplay.None, config.AssignmentConfig.DidaCommentDisplay);
            Assert.Equal(DidaSubmissionDisplay.None, config.QuizConfig.DidaSubmissionDisplay);
            Assert.Equal(DidaSubmissionDisplay.Checklist, parser.Deserialize<AssignmentConfig>("CreateScoreAndCommit: true").DidaSubmissionDisplay);
            Assert.Null(parser.Deserialize<AssignmentConfig>("CreateScoreAndCommit: true").DidaGradeDisplay);
        }

        [Fact]
        public void IndependentModesMigrateAndKeepSubmissionChecklist()
        {
            var task = new DidaTask
            {
                Kind = "CHECKLIST",
                Desc = "作业",
                Items = new List<DidaCheckItem>
                {
                    new() { Title = "已提交（提交时间：2025-01-01 10:00:00）" },
                    new() { Title = "已评分：70/100" },
                    new() { Title = "个人事项" }
                }
            };
            var modes = (DidaSubmissionDisplay.Checklist, DidaSubmissionDisplay.BulletList, DidaSubmissionDisplay.None);
            var submissions = Scores().Take(1).ToList();
            var grades = Scores().Skip(1).ToList();
            Assert.True(DidaSubmissionDisplayHelper.Apply(task, modes, submissions, grades, Comments()));
            Assert.Contains(task.Items, item => item.Title.StartsWith("[Canvas 提交] "));
            Assert.Contains(task.Items, item => item.Title == "个人事项");
            Assert.Equal(2, task.Items.Count);
            Assert.Contains("已评分：80/100", task.Desc);
            Assert.DoesNotContain("老师 评论", task.Desc);
            Assert.False(DidaSubmissionDisplayHelper.Apply(task, modes, submissions, grades, Comments()));
        }

        [Fact]
        public void EveryDisplayCombinationIsIndependentAndIdempotent()
        {
            var submissions = Scores().Take(1).ToList();
            var grades = Scores().Skip(1).ToList();
            foreach (DidaSubmissionDisplay submissionMode in Enum.GetValues(typeof(DidaSubmissionDisplay)))
            foreach (DidaSubmissionDisplay gradeMode in Enum.GetValues(typeof(DidaSubmissionDisplay)))
            foreach (DidaSubmissionDisplay commentMode in Enum.GetValues(typeof(DidaSubmissionDisplay)))
            {
                var task = new DidaTask { Content = "原文", Items = new List<DidaCheckItem> { new() { Title = "个人事项" } } };
                var modes = (submissionMode, gradeMode, commentMode);
                DidaSubmissionDisplayHelper.Apply(task, modes, submissions, grades, Comments());
                Assert.Equal(submissionMode == DidaSubmissionDisplay.Checklist, task.Items.Any(item => item.Title.StartsWith("[Canvas 提交]")));
                Assert.Equal(gradeMode == DidaSubmissionDisplay.Checklist, task.Items.Any(item => item.Title.StartsWith("[Canvas 评分]")));
                Assert.Equal(commentMode == DidaSubmissionDisplay.Checklist, task.Items.Any(item => item.Title.StartsWith("[Canvas 评论]")));
                Assert.Equal(submissionMode == DidaSubmissionDisplay.BulletList, task.Content.Contains("- 已提交"));
                Assert.Equal(gradeMode == DidaSubmissionDisplay.BulletList, task.Content.Contains("- 已评分"));
                Assert.Equal(commentMode == DidaSubmissionDisplay.BulletList, task.Content.Contains("- 老师 评论"));
                Assert.Contains(task.Items, item => item.Title == "个人事项");
                Assert.False(DidaSubmissionDisplayHelper.Apply(task, modes, submissions, grades, Comments()));
            }
        }

        [Fact]
        public void SwitchingOnlyGradeModePreservesSubmissionAndComment()
        {
            var task = new DidaTask { Content = "原文" };
            var submissions = Scores().Take(1).ToList();
            var grades = Scores().Skip(1).ToList();
            var initial = (DidaSubmissionDisplay.Checklist, DidaSubmissionDisplay.Checklist, DidaSubmissionDisplay.BulletList);
            DidaSubmissionDisplayHelper.Apply(task, initial, submissions, grades, Comments());
            var submission = task.Items.Single(item => item.Title.StartsWith("[Canvas 提交]"));
            var content = task.Content;
            var updated = (DidaSubmissionDisplay.Checklist, DidaSubmissionDisplay.None, DidaSubmissionDisplay.BulletList);
            Assert.True(DidaSubmissionDisplayHelper.Apply(task, updated, submissions, grades, Comments()));
            Assert.Same(submission, Assert.Single(task.Items));
            Assert.Equal(content, task.Content);
            Assert.False(DidaSubmissionDisplayHelper.Apply(task, updated, submissions, grades, Comments()));
        }

        [Fact]
        public void EarlierCombinedChecklistIsSplitIntoIndependentModes()
        {
            var task = new DidaTask { Kind = "CHECKLIST", Desc = "原文", Items = new List<DidaCheckItem>
            {
                new() { Title = "[Canvas 提交] 已提交（提交时间：2026-01-01 10:00:00）" },
                new() { Title = "[Canvas 提交] 已评分：80/100" }
            } };
            var modes = (DidaSubmissionDisplay.Checklist, DidaSubmissionDisplay.BulletList, DidaSubmissionDisplay.BulletList);
            DidaSubmissionDisplayHelper.Apply(task, modes, Scores().Take(1).ToList(), Scores().Skip(1).ToList(), Comments());
            Assert.DoesNotContain("评分", Assert.Single(task.Items).Title);
            Assert.Contains("- 已评分：80/100", task.Desc);
            Assert.Contains("- 老师 评论：", task.Desc);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SyncWritesUpdatesAndDoesNotRepeatUnchangedData(bool quiz)
        {
            var oldConfig = SyncConfig.Default;
            var oldClient = CanvasService.Client;
            var grade = false;
            var posts = new List<string>();
            var canvas = new FakeHandler(request =>
            {
                var path = request.RequestUri.AbsolutePath;
                if (path.EndsWith("/assignments"))
                    return Json($"[{{\"id\":1,\"name\":\"作业\",\"description\":\"正文\",\"html_url\":\"https://canvas.example/1\",\"points_possible\":100,\"is_quiz_assignment\":{quiz.ToString().ToLowerInvariant()},\"quiz_id\":2,\"has_submitted_submissions\":true}}]");
                if (path.EndsWith("/quizzes/2/submissions"))
                    return Json($"{{\"quiz_submissions\":[{{\"attempt\":1,\"workflow_state\":\"complete\",\"score\":{(grade ? "90" : "null")},\"quiz_points_possible\":100}}]}}");
                if (path.EndsWith("/submissions/self"))
                    return Json($"{{\"submitted_at\":\"2026-01-01T00:00:00Z\",\"grade\":{(grade ? "\"90\"" : "null")},\"submission_comments\":[{{\"author_name\":\"老师\",\"comment\":\"很好\"}}]}}");
                throw new InvalidOperationException(path);
            });
            var dida = new FakeHandler(request =>
            {
                posts.Add(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                return Json("{\"id\":\"task\"}");
            });
            try
            {
                CanvasService.Client = new HttpClient(canvas) { BaseAddress = new Uri("https://canvas.example") };
                SyncConfig.Default = new SyncConfig
                {
                    AssignmentConfig = new AssignmentConfig { UpdateContent = true, UpdateScoreAndCommit = true, UpdateComments = true, DidaSubmissionDisplay = DidaSubmissionDisplay.Checklist, DidaGradeDisplay = DidaSubmissionDisplay.BulletList, DidaCommentDisplay = DidaSubmissionDisplay.BulletList },
                    QuizConfig = new QuizConfig { UpdateContent = true, UpdateScoreAndCommit = true, UpdateComments = true, DidaSubmissionDisplay = DidaSubmissionDisplay.Checklist, DidaGradeDisplay = DidaSubmissionDisplay.BulletList, DidaCommentDisplay = DidaSubmissionDisplay.BulletList }
                };
                using var service = new DidaService("test-token", dida);
                var sync = new DidaSyncService(service);
                var errors = new List<string>();
                sync.OnReportProgress += state => { if (state.State == TodoSynchronizer.Core.Models.SyncStateEnum.Error) errors.Add(state.Message); };
                var task = new DidaTask { Id = "task", ProjectId = "project", Content = "正文\nTodoSync: https://canvas.example/1" };
                typeof(DidaSyncService).GetField("dicUrl", BindingFlags.NonPublic | BindingFlags.Instance)
                    .SetValue(sync, new Dictionary<string, DidaTask> { ["https://canvas.example/1"] = task });
                void Run()
                {
                    var course = new Course { Id = 1 };
                    var list = new DidaTaskList { Id = "project" };
                    if (quiz)
                        typeof(DidaSyncService).GetMethod("ProcessQuizes", BindingFlags.NonPublic | BindingFlags.Instance)
                            .Invoke(sync, new object[] { "", course, list });
                    else
                        sync.ProcessAssignments("", course, list);
                    Assert.Empty(errors);
                }

                Run();
                Assert.Single(posts);
                Assert.Contains("老师 评论：很好", task.Desc);
                Assert.DoesNotContain("90", task.Desc);
                Assert.EndsWith("TodoSync: https://canvas.example/1", task.Desc);
                var submissionItem = Assert.Single(task.Items);
                Assert.StartsWith("[Canvas 提交] ", submissionItem.Title);
                Assert.Equal(1, submissionItem.Status);
                Run();
                Assert.Single(posts);
                grade = true;
                Run();
                Assert.Equal(2, posts.Count);
                Assert.Contains("90/100", task.Desc);
                Assert.DoesNotContain("90", Assert.Single(task.Items).Title);
                Run();
                Assert.Equal(2, posts.Count);
            }
            finally
            {
                CanvasService.Client.Dispose();
                CanvasService.Client = oldClient;
                SyncConfig.Default = oldConfig;
            }
        }

        private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };

        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> respond;
            public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => this.respond = respond;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(respond(request));
        }
    }
}
