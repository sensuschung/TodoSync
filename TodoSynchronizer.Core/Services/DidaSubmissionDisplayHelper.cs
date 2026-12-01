using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using TodoSynchronizer.Core.Config;
using TodoSynchronizer.Core.Models.DidaModels;

namespace TodoSynchronizer.Core.Services
{
    internal static class DidaSubmissionDisplayHelper
    {
        private const string SubmissionStart = "<!-- TodoSync: submissions -->";
        private const string SubmissionEnd = "<!-- /TodoSync: submissions -->";
        private const string GradeStart = "<!-- TodoSync: grades -->";
        private const string GradeEnd = "<!-- /TodoSync: grades -->";
        private const string CommentStart = "<!-- TodoSync: comments -->";
        private const string CommentEnd = "<!-- /TodoSync: comments -->";
        private const string SubmissionPrefix = "[Canvas 提交] ";
        private const string GradePrefix = "[Canvas 评分] ";
        private const string CommentPrefix = "[Canvas 评论] ";

        internal record Entry(string Text, bool Checked);

        internal static string MergeCanvasContent(string current, string content)
        {
            var submissions = GetSection(current, SubmissionStart, SubmissionEnd);
            var grades = GetSection(current, GradeStart, GradeEnd);
            var comments = GetSection(current, CommentStart, CommentEnd);
            var result = content?.TrimEnd() ?? "";
            result = Append(result, submissions);
            result = Append(result, grades);
            return Append(result, comments);
        }

        internal static string CanvasContent(string current)
        {
            return RemoveSection(RemoveSection(RemoveSection(current, SubmissionStart, SubmissionEnd),
                GradeStart, GradeEnd), CommentStart, CommentEnd).Trim();
        }

        internal static bool Apply(DidaTask task,
            (DidaSubmissionDisplay Submission, DidaSubmissionDisplay Grade, DidaSubmissionDisplay Comment) modes,
            List<Entry> submissions, List<Entry> grades, List<Entry> comments, List<Entry> legacyQuizEntries = null)
        {
            foreach (var mode in new[] { modes.Submission, modes.Grade, modes.Comment })
                if (!Enum.IsDefined(typeof(DidaSubmissionDisplay), mode))
                    throw new ArgumentOutOfRangeException(nameof(modes), mode, "不支持的滴答提交信息显示方式");

            var modified = RemoveLegacyItems(task, legacyQuizEntries, comments);
            modified |= ApplySection(task, modes.Submission, submissions, SubmissionStart, SubmissionEnd, SubmissionPrefix);
            modified |= ApplySection(task, modes.Grade, grades, GradeStart, GradeEnd, GradePrefix);
            if (comments != null)
                modified |= ApplySection(task, modes.Comment, comments, CommentStart, CommentEnd, CommentPrefix);
            return modified;
        }

        private static bool ApplySection(DidaTask task, DidaSubmissionDisplay mode, List<Entry> entries,
            string start, string end, string prefix)
        {
            var modified = false;
            var useDesc = task.Kind == "CHECKLIST";
            var current = useDesc ? task.Desc : task.Content ?? task.Desc;
            var section = mode == DidaSubmissionDisplay.BulletList && entries.Count > 0
                ? start + "\n" + string.Join("\n", entries.Select(entry =>
                    "- " + entry.Text.Replace("\r\n", "\n").Replace("\n", "\n  "))) + "\n" + end
                : null;
            var oldSection = GetSection(current, start, end);
            string replacement;
            if (oldSection != null && section != null)
                replacement = current.Replace(oldSection, section).TrimEnd();
            else
            {
                var stripped = RemoveSection(current, start, end);
                var lastLine = stripped.TrimEnd().Split('\n').LastOrDefault();
                var source = lastLine?.StartsWith("TodoSync: ", StringComparison.Ordinal) == true ? lastLine : null;
                if (source != null)
                    stripped = stripped.TrimEnd().Substring(0, stripped.TrimEnd().Length - lastLine.Length).TrimEnd();
                replacement = Append(Append(stripped, section), source);
            }
            if ((current ?? "").TrimEnd() != replacement)
            {
                if (useDesc)
                    task.Desc = replacement;
                else
                    task.Content = replacement;
                modified = true;
            }

            var items = task.Items;
            var existing = items?.Where(item => item.Title?.StartsWith(prefix, StringComparison.Ordinal) == true).ToList()
                ?? new List<DidaCheckItem>();
            if (mode != DidaSubmissionDisplay.Checklist)
            {
                foreach (var item in existing)
                    items.Remove(item);
                return modified || existing.Count > 0;
            }

            if (entries.Count > 0 && items == null)
                task.Items = items = new List<DidaCheckItem>();
            for (var i = 0; i < entries.Count; i++)
            {
                var title = prefix + entries[i].Text;
                var status = entries[i].Checked ? 1 : 0;
                if (i >= existing.Count)
                {
                    items.Add(new DidaCheckItem { Title = title, Status = status });
                    modified = true;
                }
                else if (existing[i].Title != title || existing[i].Status != status)
                {
                    existing[i].Title = title;
                    existing[i].Status = status;
                    modified = true;
                }
            }
            foreach (var item in existing.Skip(entries.Count))
            {
                items.Remove(item);
                modified = true;
            }
            return modified;
        }

        private static bool RemoveLegacyItems(DidaTask task, List<Entry> legacyQuizEntries, List<Entry> comments)
        {
            var items = task.Items;
            if (items == null || items.Count == 0)
                return false;
            var legacy = new List<DidaCheckItem>();
            if (legacyQuizEntries == null && items.Count >= 2
                && (items[0].Title == "未提交" || items[0].Title?.StartsWith("已提交（提交时间：", StringComparison.Ordinal) == true)
                && (items[1].Title == "未评分" || items[1].Title?.StartsWith("已评分：", StringComparison.Ordinal) == true))
            {
                legacy.Add(items[0]);
                legacy.Add(items[1]);
                if (comments != null)
                    legacy.AddRange(items.Skip(2).Where(item => comments.Any(entry => entry.Text == item.Title)));
            }
            else if (legacyQuizEntries != null)
            {
                legacy.AddRange(items.Where(item => legacyQuizEntries.Any(entry => entry.Text == item.Title)));
            }
            foreach (var item in legacy)
                items.Remove(item);
            return legacy.Count > 0;
        }

        private static string GetSection(string text, string start, string end)
        {
            if (string.IsNullOrEmpty(text))
                return null;
            var starts = Regex.Matches(text, "^" + Regex.Escape(start) + @"\r?$", RegexOptions.Multiline);
            var ends = Regex.Matches(text, "^" + Regex.Escape(end) + @"\r?$", RegexOptions.Multiline);
            if (starts.Count == 0 && ends.Count == 0)
                return null;
            if (starts.Count != 1 || ends.Count != 1 || ends[0].Index < starts[0].Index)
                throw new InvalidOperationException("滴答任务中的 TodoSync 信息区标记不完整或重复");
            return text.Substring(starts[0].Index, ends[0].Index + end.Length - starts[0].Index);
        }

        private static string RemoveSection(string text, string start, string end)
        {
            var section = GetSection(text, start, end);
            return section == null ? text ?? "" : text.Replace(section, "").TrimEnd();
        }

        private static string Append(string text, string suffix)
        {
            text = (text ?? "").TrimEnd();
            return string.IsNullOrEmpty(suffix) ? text : text.Length == 0 ? suffix : text + "\n\n" + suffix;
        }
    }
}
