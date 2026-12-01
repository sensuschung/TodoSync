using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using TodoSynchronizer.Core.Config;
using TodoSynchronizer.Core.Extensions;
using TodoSynchronizer.Core.Helpers;
using TodoSynchronizer.Core.Models;
using TodoSynchronizer.Core.Models.CanvasModels;
using TodoSynchronizer.Core.Models.DidaModels;

namespace TodoSynchronizer.Core.Services
{
    public class DidaSyncService
    {
        private const string SourcePrefix = "TodoSync: ";
        private readonly DidaService didaService;
        private readonly DidaSourceIndex sourceIndex;
        private Dictionary<string, DidaTask> dicUrl;
        private Dictionary<string, DidaTaskList> dicCategory;
        private int sourceCommentsCreated;
        public int CourseCount, ItemCount, UpdateCount, FailedCount;

        public DidaSyncService(DidaService didaService, string indexPath = null)
        {
            this.didaService = didaService;
            indexPath ??= Environment.GetEnvironmentVariable("DIDA_SOURCE_INDEX")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TodoSync", "dida-source-index.bin");
            sourceIndex = new DidaSourceIndex(indexPath, didaService.GetSourceIndexKey());
        }

        private string message;
        public string Message
        {
            get { return message; }
            set { 
                message = value;
                OnReportProgress.Invoke(new SyncState(SyncStateEnum.Progress, value));
            }
        }

        public delegate void ReportProgressDelegate(SyncState state);

        public event ReportProgressDelegate OnReportProgress;

        public void Go()
        {
            try
            {
                Sync();
            }
            finally
            {
                try
                {
                    sourceIndex.Save();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
                {
                    Message = "无法保存滴答任务来源索引，下次同步将重新查询未缓存的评论";
                }
            }
        }

        private void Sync()
        {
            #region 初始化
            CourseCount = 0;
            ItemCount = 0;
            UpdateCount = 0;
            FailedCount = 0;
            sourceCommentsCreated = 0;
            #endregion

            List<Course> courses;
            #region 读取 Canvas 课程列表
            Message = "读取 Canvas 课程列表";
            try
            {
                courses = CanvasService.ListCourses();
                if (courses == null)
                    throw new Exception("Canvas 课程列表为空");
            }
            catch (Exception ex)
            {
                OnReportProgress.Invoke(new SyncState(SyncStateEnum.Error, ex.ToString()));
                return;
            }
            #endregion

            #region 检查滴答清单
            Message = "检查滴答清单";
            try
            {
                dicCategory = new Dictionary<string, DidaTaskList>();
                var projects = didaService.ListProjects();
                var resolvedLists = new Dictionary<string, DidaTaskList>();

                void FindList(string cat, string name)
                {
                    if (resolvedLists.TryGetValue(name, out var resolvedTaskList))
                    {
                        dicCategory.Add(cat, resolvedTaskList);
                        return;
                    }

                    var taskList = projects.Find(x => x.Closed != true && x.Kind != "NOTE" && x.Name?.CleanEmoji() == name);

                    if (taskList == null)
                        taskList = didaService.AddTaskList(name);

                    Message = $"找到滴答清单：{taskList.Name}";
                    resolvedLists[name] = taskList;
                    dicCategory.Add(cat, taskList);
                }

                if (SyncConfig.Default.NotificationConfig.Enabled)
                    FindList("notification", CanvasStringTemplateHelper.GetNotificationListName());

                if (SyncConfig.Default.QuizConfig.Enabled)
                    FindList("quiz", SyncConfig.Default.ListNamesForCategory.QuizListName);
                if (SyncConfig.Default.DiscussionConfig.Enabled)
                    FindList("discussion", SyncConfig.Default.ListNamesForCategory.DiscussionListName);
                if (SyncConfig.Default.AssignmentConfig.Enabled)
                    FindList("assignment", SyncConfig.Default.ListNamesForCategory.AssignmentListName);
                if (SyncConfig.Default.AnouncementConfig.Enabled)
                    FindList("anouncement", SyncConfig.Default.ListNamesForCategory.AnouncementListName);
            }
            catch (Exception ex)
            {
                OnReportProgress.Invoke(new SyncState(SyncStateEnum.Error, ex.ToString()));
                return;
            }
            #endregion

            #region 读取滴答清单任务与 Canvas 来源
            Message = "读取滴答清单任务与 Canvas 来源";
            try
            {
                dicUrl = new Dictionary<string, DidaTask>();
                int indexHits = 0, noSourceHits = 0, commentReads = 0;
                foreach (var projectId in dicCategory.Values.Select(project => project.Id).Distinct())
                {
                    var isNotificationList = dicCategory.TryGetValue("notification", out var notificationList)
                        && notificationList.Id == projectId;
                    var tasks = didaService.GetTasks(projectId).Concat(didaService.GetCompleted(projectId));
                    var liveIds = new HashSet<string>();
                    foreach (var task in tasks)
                    {
                        if (!liveIds.Add(task.Id))
                            continue;

                        var source = ReadSource(task.Desc) ?? ReadSource(task.Content);
                        if (source == null && sourceIndex.TryGetSource(projectId, task.Id, out var cachedSource))
                        {
                            if (cachedSource == null)
                            {
                                noSourceHits++;
                                continue;
                            }

                            if (IsCanvasUrl(cachedSource) || (isNotificationList && long.TryParse(cachedSource, out _)))
                            {
                                source = cachedSource;
                                indexHits++;
                                if (sourceIndex.NeedsComment(projectId, task.Id))
                                {
                                    commentReads++;
                                    var comments = didaService.ListTaskComments(projectId, task.Id);
                                    if (!comments.Any(comment => comment.Title?.Trim() == source))
                                        AddSourceComment(task, source);
                                }
                            }
                        }

                        if (source == null)
                        {
                            // 旧版本将 Canvas 链接或全局通知 ID 写入任务评论。
                            commentReads++;
                            source = didaService.ListTaskComments(projectId, task.Id)
                                .Select(comment => comment.Title?.Trim())
                                .FirstOrDefault(title => IsCanvasUrl(title) || (isNotificationList && long.TryParse(title, out _)));
                        }

                        sourceIndex.Remember(projectId, task.Id, source);
                        if (source != null)
                            dicUrl.TryAdd(source, task);
                    }

                    sourceIndex.RemoveMissing(projectId, liveIds);
                }
                Message = $"滴答任务来源索引命中 {indexHits} 项，跳过无来源任务 {noSourceHits} 项，读取评论 {commentReads} 次";
            }
            catch (Exception ex)
            {
                OnReportProgress.Invoke(new SyncState(SyncStateEnum.Error, ex.ToString()));
                return;
            }
            #endregion

            #region 处理全局通知
            if (SyncConfig.Default.NotificationConfig.Enabled)
            {
                ProcessNotifications();
            }
            #endregion

            #region Main
            try
            {
                foreach (var course in courses)
                {
                    CourseCount++;
                    if (SyncConfig.Default.AssignmentConfig.Enabled)
                        ProcessAssignments(GetCourseMessage(course), course, dicCategory["assignment"]);
                    if (SyncConfig.Default.AnouncementConfig.Enabled)
                        ProcessAnouncements(GetCourseMessage(course), course, dicCategory["anouncement"]);
                    if (SyncConfig.Default.QuizConfig.Enabled)
                        ProcessQuizes(GetCourseMessage(course), course, dicCategory["quiz"]);
                    if (SyncConfig.Default.DiscussionConfig.Enabled)
                        ProcessDiscussions(GetCourseMessage(course), course, dicCategory["discussion"]);
                }
            }
            catch (Exception ex)
            {
                OnReportProgress.Invoke(new SyncState(SyncStateEnum.Error, ex.ToString()));
                return;
            }
            #endregion

            #region 完成
            OnReportProgress.Invoke(new SyncState(
                SyncStateEnum.Finished,
                $"完成！已处理 {CourseCount} 门课程中的 {ItemCount} 个项目，更新 {UpdateCount} 个项目，写入来源评论 {sourceCommentsCreated} 条"
            ));
            #endregion
        }

        #region Assignments
        public void ProcessAssignments(string message_prefix, Course course, DidaTaskList taskList)
        {
            Message = message_prefix + "作业";
            try
            {
                var assignments = CanvasService.ListAssignments(course.Id.ToString());
                if (assignments == null)
                    return;
                if (assignments.Count == 0)
                    return;

                foreach (var assignment in assignments)
                {
                    if (assignment.IsQuizAssignment) continue;
                    if (SyncConfig.Default.IgnoreTooOldItems)
                        if (assignment?.DueAt?.ToUniversalTime() < DateTime.Now.AddDays(-14).ToUniversalTime())
                            continue;
                    ItemCount++;
                    Message = message_prefix + GetItemMessage(assignment);
                    var source = assignment.HtmlUrl;
                    var isNew = !dicUrl.TryGetValue(source, out var didaTask);
                    didaTask ??= new DidaTask { ProjectId = taskList.Id };
                    var updated = UpdateCanvasItem(course, assignment, didaTask, SyncConfig.Default.AssignmentConfig);

                    var assignmentConfig = SyncConfig.Default.AssignmentConfig;
                    if (isNew ? assignmentConfig.CreateScoreAndCommit : assignmentConfig.UpdateScoreAndCommit)
                    {
                        var submissions = new List<DidaSubmissionDisplayHelper.Entry>();
                        var grades = new List<DidaSubmissionDisplayHelper.Entry>();
                        var syncComments = isNew ? assignmentConfig.CreateComments : assignmentConfig.UpdateComments;
                        var comments = syncComments ? new List<DidaSubmissionDisplayHelper.Entry>() : null;
                        if (assignment.HasSubmittedSubmissions)
                        {
                            var submission = CanvasService.GetAssignmentSubmisson(course.Id.ToString(), assignment.Id.ToString())
                                ?? throw new InvalidDataException("获取 Canvas 作业提交信息失败");
                            submissions.Add(new DidaSubmissionDisplayHelper.Entry(
                                CanvasStringTemplateHelper.GetSubmissionDesc(assignment, submission), submission.SubmittedAt != null));
                            if (submission.Grade != null || submission.Score.HasValue)
                                grades.Add(new DidaSubmissionDisplayHelper.Entry(
                                    CanvasStringTemplateHelper.GetGradeDesc(assignment, submission), true));
                            if (comments != null && submission.SubmissionComments != null)
                                comments.AddRange(submission.SubmissionComments.Select(comment =>
                                    new DidaSubmissionDisplayHelper.Entry(CanvasStringTemplateHelper.GetSubmissionComment(comment), true)));
                        }
                        updated |= DidaSubmissionDisplayHelper.Apply(didaTask,
                            (assignmentConfig.DidaSubmissionDisplay,
                             assignmentConfig.DidaGradeDisplay ?? assignmentConfig.DidaSubmissionDisplay,
                             assignmentConfig.DidaCommentDisplay ?? assignmentConfig.DidaSubmissionDisplay),
                            submissions, grades, comments);
                    }

                    if (updated)
                        SaveTask(source, didaTask);
                }
            }
            catch (Exception ex)
            {
                OnReportProgress.Invoke(new SyncState(SyncStateEnum.Error, ex.ToString()));
                return;
            }
        }
        #endregion

        #region Discussions
        private void ProcessDiscussions(string message_prefix, Course course, DidaTaskList taskList)
        {
            Message = message_prefix + "讨论";
            try
            {
                var discussions = CanvasService.ListDiscussions(course.Id.ToString());
                if (discussions == null)
                    return;
                if (discussions.Count == 0)
                    return;

                foreach (var discussion in discussions)
                {
                    if (SyncConfig.Default.IgnoreTooOldItems)
                        if (discussion?.PostedAt?.ToUniversalTime() < DateTime.Now.AddDays(-14).ToUniversalTime())
                            continue;
                    ItemCount++;
                    Message = message_prefix + GetItemMessage(discussion);
                    var source = discussion.HtmlUrl;
                    dicUrl.TryGetValue(source, out var didaTask);
                    didaTask ??= new DidaTask { ProjectId = taskList.Id };
                    var updated = UpdateCanvasItem(course, discussion, didaTask, SyncConfig.Default.DiscussionConfig);

                    if (updated)
                        SaveTask(source, didaTask);
                }
            }
            catch (Exception ex)
            {
                OnReportProgress.Invoke(new SyncState(SyncStateEnum.Error, ex.ToString()));
                return;
            }
        }
        #endregion

        #region Quizes
        private void ProcessQuizes(string message_prefix, Course course, DidaTaskList taskList)
        {
            Message = message_prefix + "测验";
            try
            {
                var assignments = CanvasService.ListAssignments(course.Id.ToString());
                if (assignments == null)
                    return;
                if (assignments.Count == 0)
                    return;

                foreach (var assignment in assignments)
                {
                    if (!assignment.IsQuizAssignment) continue;
                    if (SyncConfig.Default.IgnoreTooOldItems)
                        if (assignment?.DueAt?.ToUniversalTime() < DateTime.Now.AddDays(-14).ToUniversalTime())
                            continue;
                    ItemCount++;
                    Message = message_prefix + GetItemMessage(assignment);
                    var source = assignment.HtmlUrl;
                    var isNew = !dicUrl.TryGetValue(source, out var didaTask);
                    didaTask ??= new DidaTask { ProjectId = taskList.Id };
                    var updated = UpdateCanvasItem(course, assignment, didaTask, SyncConfig.Default.QuizConfig);

                    var quizConfig = SyncConfig.Default.QuizConfig;
                    if (isNew ? quizConfig.CreateScoreAndCommit : quizConfig.UpdateScoreAndCommit)
                    {
                        var submissionEntries = new List<DidaSubmissionDisplayHelper.Entry>();
                        var grades = new List<DidaSubmissionDisplayHelper.Entry>();
                        var legacyEntries = new List<DidaSubmissionDisplayHelper.Entry>();
                        var syncComments = isNew ? quizConfig.CreateComments : quizConfig.UpdateComments;
                        var comments = syncComments ? new List<DidaSubmissionDisplayHelper.Entry>() : null;
                        if (assignment.HasSubmittedSubmissions)
                        {
                            var submissions = CanvasService.ListQuizSubmissons(course.Id.ToString(), assignment.QuizId.ToString())
                                ?? throw new InvalidDataException("获取 Canvas 测验提交信息失败");
                            foreach (var submission in submissions)
                            {
                                var legacy = CanvasStringTemplateHelper.GetSubmissionDesc(assignment, submission);
                                legacyEntries.Add(new DidaSubmissionDisplayHelper.Entry(legacy, true));
                                var submitted = submission.WorkflowState == "complete" || submission.WorkflowState == "pending_review";
                                var time = submission.FinishedAt.HasValue
                                    ? $"（提交时间：{submission.FinishedAt.Value.AddHours(8):yyyy-MM-dd HH:mm:ss}）" : "";
                                submissionEntries.Add(new DidaSubmissionDisplayHelper.Entry(
                                    submitted ? $"尝试 {submission.Attempt} 已提交{time}" : legacy, submitted));
                                if (submission.Score.HasValue)
                                {
                                    var pending = submission.WorkflowState == "pending_review" ? "（*有些问题尚未计分）" : "";
                                    grades.Add(new DidaSubmissionDisplayHelper.Entry(
                                        $"尝试 {submission.Attempt}：{submission.Score}/{submission.QuizPointsPossible}{pending}",
                                        submission.WorkflowState != "pending_review"));
                                }
                            }
                            if (comments != null)
                            {
                                var submission = CanvasService.GetAssignmentSubmisson(course.Id.ToString(), assignment.Id.ToString())
                                    ?? throw new InvalidDataException("获取 Canvas 测验评论失败");
                                if (submission.SubmissionComments != null)
                                    comments.AddRange(submission.SubmissionComments.Select(comment =>
                                        new DidaSubmissionDisplayHelper.Entry(CanvasStringTemplateHelper.GetSubmissionComment(comment), true)));
                            }
                        }
                        updated |= DidaSubmissionDisplayHelper.Apply(didaTask,
                            (quizConfig.DidaSubmissionDisplay,
                             quizConfig.DidaGradeDisplay ?? quizConfig.DidaSubmissionDisplay,
                             quizConfig.DidaCommentDisplay ?? quizConfig.DidaSubmissionDisplay),
                            submissionEntries, grades, comments, legacyEntries);
                    }

                    if (updated)
                        SaveTask(source, didaTask);
                }
            }
            catch (Exception ex)
            {
                OnReportProgress.Invoke(new SyncState(SyncStateEnum.Error, ex.ToString()));
                return;
            }
        }
        #endregion

        #region Anouncements
        private void ProcessAnouncements(string message_prefix, Course course, DidaTaskList taskList)
        {
            Message = message_prefix + "公告";
            try
            {
                var anouncements = CanvasService.ListAnouncements(course.Id.ToString());
                if (anouncements == null)
                    return;
                if (anouncements.Count == 0)
                    return;

                foreach (var anouncement in anouncements)
                {
                    if (SyncConfig.Default.IgnoreTooOldItems)
                        if (anouncement?.PostedAt?.ToUniversalTime() < DateTime.Now.AddDays(-14).ToUniversalTime())
                            continue;
                    ItemCount++;
                    Message = message_prefix + GetItemMessage(anouncement);
                    var source = anouncement.HtmlUrl;
                    dicUrl.TryGetValue(source, out var didaTask);
                    didaTask ??= new DidaTask { ProjectId = taskList.Id };
                    var updated = UpdateCanvasItem(course, anouncement, didaTask, SyncConfig.Default.AnouncementConfig);

                    if (updated)
                        SaveTask(source, didaTask);
                }
            }
            catch (Exception ex)
            {
                OnReportProgress.Invoke(new SyncState(SyncStateEnum.Error, ex.ToString()));
                return;
            }
        }
        #endregion

        #region Notification
        public void ProcessNotifications()
        {
            try
            {
                Message = "处理全局通知";

                var notifications = CanvasService.ListNotifications();
                if (notifications == null)
                    return;
                if (notifications.Count == 0)
                    return;

                
                var notilist = dicCategory["notification"];
                foreach (var notification in notifications)
                {
                    ItemCount++;
                    Message = "处理全局通知 " + notification.Subject;
                    var source = notification.Id.ToString();
                    if (!dicUrl.TryGetValue(source, out var didaTask))
                        didaTask = new DidaTask { ProjectId = notilist.Id };

                    var updated = UpdateCanvasItem(null, notification, didaTask, SyncConfig.Default.NotificationConfig);
                    if (updated)
                        SaveTask(source, didaTask);
                }
            }
            catch (Exception ex)
            {
                OnReportProgress.Invoke(new SyncState(SyncStateEnum.Error, ex.ToString()));
                return;
            }
        }
        #endregion

        #region Common
        private void SaveTask(string source, DidaTask task)
        {
            var isNew = task.Id == null;
            if (task.Items?.Count > 0 && task.Kind != "CHECKLIST")
            {
                task.Desc = task.Content ?? task.Desc;
                task.Content = null;
                task.Kind = "CHECKLIST";
            }

            didaService.SaveTask(task);
            dicUrl[source] = task;
            if (isNew)
            {
                // 先保存已创建的滴答 ID，评论失败后下次可以补写评论。
                sourceIndex.Remember(task.ProjectId, task.Id, source, needsComment: true);
                sourceIndex.Save();
                AddSourceComment(task, source);
            }

            sourceIndex.Remember(task.ProjectId, task.Id, source);
            UpdateCount++;
        }

        private void AddSourceComment(DidaTask task, string source)
        {
            didaService.AddTaskComment(task.ProjectId, task.Id, source);
            sourceCommentsCreated++;
        }

        private static bool IsCanvasUrl(string source)
        {
            return Uri.TryCreate(source, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                && string.Equals(uri.Host, CanvasService.Client?.BaseAddress?.Host, StringComparison.OrdinalIgnoreCase);
        }

        private static string ReadSource(string description)
        {
            var lastLine = description?.TrimEnd().Split('\n').LastOrDefault();
            return lastLine != null && lastLine.StartsWith(SourcePrefix, StringComparison.Ordinal)
                ? lastLine.Substring(SourcePrefix.Length).Trim()
                : null;
        }

        private static string WithoutSource(string description)
        {
            if (ReadSource(description) == null)
                return description;

            var index = description.TrimEnd().LastIndexOf('\n');
            return index < 0 ? "" : description.Substring(0, index).TrimEnd();
        }

        public bool UpdateCanvasItem(Course course, ICanvasItem item, DidaTask didaTask, ICanvasItemConfig config)
        {
            var isNew = didaTask.Id == null;
            var modified = isNew;
            if (isNew || config.UpdateTitle)
            {
                var title = CanvasStringTemplateHelper.GetTitle(course, item);
                if (title.Trim() != didaTask.Title?.Trim())
                {
                    didaTask.Title = title;
                    modified = true;
                }
            }

            if (isNew ? config.CreateContent : config.UpdateContent)
            {
                var content = CanvasStringTemplateHelper.GetContent(item);
                var current = didaTask.Kind == "CHECKLIST" ? didaTask.Desc : didaTask.Content ?? didaTask.Desc;
                if (content.Trim() != DidaSubmissionDisplayHelper.CanvasContent(WithoutSource(current)))
                {
                    var merged = DidaSubmissionDisplayHelper.MergeCanvasContent(WithoutSource(current), content);
                    var source = ReadSource(current);
                    if (source != null)
                        merged += (merged.Length == 0 ? "" : "\n") + SourcePrefix + source;
                    if (didaTask.Kind == "CHECKLIST")
                        didaTask.Desc = merged;
                    else
                        didaTask.Content = merged;
                    modified = true;
                }
            }

            if (isNew ? config.CreateDueDate : config.UpdateDueDate)
            {
                var date = CanvasPreference.GetDueTime(item)?.ToUniversalTime();
                if (date != didaTask.DueDate)
                {
                    didaTask.DueDate = didaTask.StartDate = date;
                    if (date.HasValue)
                        didaTask.TimeZone = "Asia/Shanghai";
                    modified = true;
                }
            }

            if (isNew ? config.CreateRemind : config.UpdateRemind)
            {
                var remindTime = CanvasPreference.GetRemindBefore(config);
                if (remindTime.HasValue && didaTask.StartDate.HasValue)
                {
                    var trigger = CanvasStringTemplateHelper.GetTrigger(remindTime.Value);
                    if (trigger != didaTask.Reminders?.FirstOrDefault())
                    {
                        didaTask.Reminders = new List<string> { trigger };
                        modified = true;
                    }
                }
            }

            if (isNew ? config.CreateImportance : config.UpdateImportance)
            {
                var priority = config.SetImportance ? 5 : 0;
                if (didaTask.Priority != priority)
                {
                    didaTask.Priority = priority;
                    modified = true;
                }
            }

            return modified;
        }

        private string GetCourseMessage(Course course)
        {
            return $"处理课程 {(SyncConfig.Default.VerboseMode ? course.Name : CourseCount)} ";
        }

        private string GetItemMessage(ICanvasItem item)
        {
            return $"{item.GetItemName()} {(SyncConfig.Default.VerboseMode ? item.Title : ItemCount)} ";
        }


        #endregion
    }
}
