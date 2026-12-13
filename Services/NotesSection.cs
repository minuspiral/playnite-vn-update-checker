namespace VNUpdateChecker.Services
{
    /// <summary>
    /// ゲームのノート内にプラグインが書き込むセクション（開始・終了マーカーで囲んだ範囲）の操作。
    /// ユーザーが書いたノートの他の部分には触れない。
    /// </summary>
    public static class NotesSection
    {
        /// <summary>セクションの開始マーカー</summary>
        public const string StartMarker = "--- VN Update Checker ---";

        /// <summary>セクションの終了マーカー</summary>
        public const string EndMarker = "--- /VN Update Checker ---";

        /// <summary>ノートにプラグインのセクションが含まれているか。</summary>
        public static bool Contains(string notes)
        {
            return TryFind(notes, out _, out _);
        }

        /// <summary>
        /// ノート内のセクションを新しい内容に置き換える。セクションがなければ末尾に追加する。
        /// </summary>
        /// <param name="notes">現在のノート（null可）</param>
        /// <param name="section">マーカーを含むセクション全体</param>
        public static string Upsert(string notes, string section)
        {
            notes = notes ?? "";

            if (TryFind(notes, out int start, out int end))
            {
                notes = notes.Substring(0, start) + section + notes.Substring(end);
            }
            else
            {
                if (!string.IsNullOrEmpty(notes) && !notes.EndsWith("\n"))
                    notes += "\n\n";
                else if (!string.IsNullOrEmpty(notes))
                    notes += "\n";
                notes += section;
            }

            return notes.Trim();
        }

        /// <summary>ノートからセクションを取り除く。セクションがなければそのまま返す。</summary>
        public static string Remove(string notes)
        {
            if (!TryFind(notes, out int start, out int end)) return notes;

            var before = notes.Substring(0, start).TrimEnd();
            var after = notes.Substring(end).TrimStart();

            if (before.Length == 0) return after;
            if (after.Length == 0) return before;
            return before + "\n\n" + after;
        }

        private static bool TryFind(string notes, out int start, out int end)
        {
            start = -1;
            end = -1;
            if (string.IsNullOrEmpty(notes)) return false;

            start = notes.IndexOf(StartMarker, System.StringComparison.Ordinal);
            if (start < 0) return false;

            var endIdx = notes.IndexOf(EndMarker, start, System.StringComparison.Ordinal);
            if (endIdx < 0) return false;

            end = endIdx + EndMarker.Length;
            return true;
        }
    }
}
