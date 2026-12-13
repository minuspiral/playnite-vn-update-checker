using VNUpdateChecker.Models;
using Playnite.SDK;
using Playnite.SDK.Data;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace VNUpdateChecker
{
    public class VNUpdateCheckerSettings : ObservableObject, ISettings
    {
        private static readonly ILogger Logger = LogManager.GetLogger();

        /// <summary>キャッシュ有効期間の下限（時間）</summary>
        public const int MinCacheExpirationHours = 1;

        /// <summary>キャッシュ有効期間の上限（時間）= 1年</summary>
        public const int MaxCacheExpirationHours = 8760;

        private readonly VNUpdateCheckerPlugin _plugin;

        /// <summary>キャッシュ有効期間（時間）</summary>
        public int CacheExpirationHours { get; set; } = 24;

        /// <summary>手動ゲームマッピング (PlayniteGameId → ErogameScapeId)</summary>
        public Dictionary<string, int> ManualGameMappings { get; set; } = new Dictionary<string, int>();

        /// <summary>ゲーム毎の更新追跡ステータス</summary>
        public Dictionary<string, GameUpdateStatus> GameStatuses { get; set; } = new Dictionary<string, GameUpdateStatus>();

        private string _cacheExpirationHoursText;

        /// <summary>
        /// 設定画面のテキストボックス用。数値以外も入力できるため文字列のまま受け取り、
        /// <see cref="VerifySettings"/> で検証してから <see cref="CacheExpirationHours"/> に反映する。
        /// </summary>
        [DontSerialize]
        public string CacheExpirationHoursText
        {
            get => _cacheExpirationHoursText;
            set => SetValue(ref _cacheExpirationHoursText, value);
        }

        // ISettings用の前回値バックアップ
        private VNUpdateCheckerSettings _previousSettings;

        public VNUpdateCheckerSettings() { }

        public VNUpdateCheckerSettings(VNUpdateCheckerPlugin plugin)
        {
            _plugin = plugin;

            try
            {
                var saved = plugin.LoadPluginSettings<VNUpdateCheckerSettings>();
                if (saved != null)
                {
                    CacheExpirationHours = saved.CacheExpirationHours;
                    ManualGameMappings = saved.ManualGameMappings ?? new Dictionary<string, int>();
                    GameStatuses = saved.GameStatuses ?? new Dictionary<string, GameUpdateStatus>();
                }
            }
            catch (Exception ex)
            {
                // 設定ファイル破損時はデフォルト値で起動（プラグイン全体のロード失敗を防ぐ）
                Logger.Error(ex, "設定の読み込みに失敗しました。デフォルト値で起動します。");
            }

            if (CacheExpirationHours < MinCacheExpirationHours || CacheExpirationHours > MaxCacheExpirationHours)
            {
                Logger.Warn($"キャッシュ有効期間の保存値が範囲外のため24時間に戻します: {CacheExpirationHours}");
                CacheExpirationHours = 24;
            }

            CacheExpirationHoursText = CacheExpirationHours.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>設定画面を開いたときに呼ばれる。キャンセルに備えて現在値を退避する。</summary>
        public void BeginEdit()
        {
            CacheExpirationHoursText = CacheExpirationHours.ToString(CultureInfo.InvariantCulture);

            _previousSettings = new VNUpdateCheckerSettings
            {
                CacheExpirationHours = CacheExpirationHours,
                ManualGameMappings = new Dictionary<string, int>(ManualGameMappings),
                // 値のGameUpdateStatusは可変オブジェクトなので1件ずつ複製する
                GameStatuses = GameStatuses.ToDictionary(
                    kv => kv.Key,
                    kv => kv.Value?.Clone())
            };
        }

        /// <summary>設定画面をキャンセルしたときに呼ばれる。退避した値に戻す。</summary>
        public void CancelEdit()
        {
            if (_previousSettings != null)
            {
                CacheExpirationHours = _previousSettings.CacheExpirationHours;
                ManualGameMappings = new Dictionary<string, int>(_previousSettings.ManualGameMappings);
                GameStatuses = _previousSettings.GameStatuses.ToDictionary(
                    kv => kv.Key,
                    kv => kv.Value?.Clone());

                // 退避データは1回限り。古い退避データで後からチェック結果を巻き戻さないよう破棄する
                _previousSettings = null;
            }

            CacheExpirationHoursText = CacheExpirationHours.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>設定画面で確定したときに呼ばれる（<see cref="VerifySettings"/> 通過後）。</summary>
        public void EndEdit()
        {
            if (TryParseCacheExpirationHours(CacheExpirationHoursText, out int hours))
            {
                CacheExpirationHours = hours;
            }

            _previousSettings = null;
            _plugin?.SavePluginSettings(this);
        }

        /// <summary>設定画面の入力値を検証する。エラーがあれば Playnite がダイアログで表示する。</summary>
        public bool VerifySettings(out List<string> errors)
        {
            errors = new List<string>();

            if (!TryParseCacheExpirationHours(CacheExpirationHoursText, out _))
            {
                errors.Add(
                    $"キャッシュ有効期間は {MinCacheExpirationHours}〜{MaxCacheExpirationHours} の整数（時間）で入力してください。");
            }

            return errors.Count == 0;
        }

        /// <summary>
        /// キャッシュ有効期間の入力文字列を検証して数値にする。全角数字も受け付ける。
        /// </summary>
        public static bool TryParseCacheExpirationHours(string text, out int hours)
        {
            hours = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;

            // 日本語IMEで入力されやすい全角数字を半角に揃える
            var normalized = new string(text.Trim()
                .Select(c => c >= '０' && c <= '９' ? (char)(c - '０' + '0') : c)
                .ToArray());

            if (!int.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                return false;

            if (value < MinCacheExpirationHours || value > MaxCacheExpirationHours)
                return false;

            hours = value;
            return true;
        }

        /// <summary>現在の設定とチェック状態を保存する。</summary>
        public void Save()
        {
            _plugin?.SavePluginSettings(this);
        }
    }
}
