using Playnite.SDK;
using Playnite.SDK.Data;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VNUpdateChecker.Services
{
    /// <summary>VNDBのパッチリリース情報の要約</summary>
    public class VndbReleaseInfo
    {
        /// <summary>最新パッチのバージョン番号（リリース名にバージョン表記がなければ null）</summary>
        public string LatestPatchVersion { get; set; }

        /// <summary>最新パッチのリリース日（日付が確定していなければ null）</summary>
        public DateTime? LatestPatchDate { get; set; }

        /// <summary>パッチリリースの件数</summary>
        public int PatchCount { get; set; }
    }

    /// <summary>VNDB release API のレスポンス</summary>
    public class VndbReleaseResponse
    {
        [SerializationPropertyName("results")]
        public List<VndbRelease> Results { get; set; }

        [SerializationPropertyName("more")]
        public bool More { get; set; }
    }

    /// <summary>VNDB release API のリリース1件</summary>
    public class VndbRelease
    {
        [SerializationPropertyName("id")]
        public string Id { get; set; }

        [SerializationPropertyName("title")]
        public string Title { get; set; }

        [SerializationPropertyName("alttitle")]
        public string AltTitle { get; set; }

        /// <summary>"2020-05-29" のほか "2020-05"、"2020"、"TBA" などの形式もある</summary>
        [SerializationPropertyName("released")]
        public string Released { get; set; }

        [SerializationPropertyName("extlinks")]
        public List<VndbExtLink> ExtLinks { get; set; }
    }

    /// <summary>VNDB リリースの外部リンク</summary>
    public class VndbExtLink
    {
        [SerializationPropertyName("url")]
        public string Url { get; set; }
    }

    /// <summary>
    /// VNDB API (https://api.vndb.org/kana) クライアント。
    /// リクエスト間隔は1.5秒以上あけ、一時的なエラーはリトライする。
    /// </summary>
    public class VndbApiClient
    {
        private const string ReleaseEndpoint = "https://api.vndb.org/kana/release";

        private static readonly HttpClient HttpClient;
        private static readonly Regex VndbIdRegex = new Regex(@"vndb\.org/v(\d+)", RegexOptions.Compiled);
        // VNDBのextlinksは旧ドメイン(erogamescape.dyndns.org)のままだが、新ドメインにも対応しておく
        private static readonly Regex EgsUrlRegex = new Regex(
            @"erogamescape\.(?:dyndns\.)?org/.*game\.php\?game=(\d+)", RegexOptions.Compiled);
        // VNDBのリリースにはバージョン専用の項目がないため、リリース名の表記（"ver1.02"、"v1.2"、"1.0.3"）から読み取る。
        // 「Chapter 9」や続編の「2」などを拾わないよう、ver/v の接頭辞つき、または3区切りの数値に限る。
        private static readonly Regex TitleVersionRegex = new Regex(
            @"(?<![A-Za-z])(?:ver\.?\s*|v)(\d+\.\d+(?:\.\d+)*)|(?<![\d.])(\d+\.\d+\.\d+)(?![\d.])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static DateTime _lastRequestTime = DateTime.MinValue;
        private static readonly object _rateLimitLock = new object();
        private const int RateLimitMs = 1500;

        private readonly ILogger _logger;

        static VndbApiClient()
        {
            HttpClient = new HttpClient();
            HttpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            HttpClient.Timeout = TimeSpan.FromSeconds(10);
        }

        public VndbApiClient(ILogger logger)
        {
            _logger = logger;
        }

        /// <summary>VNDBのURL（https://vndb.org/v12345 形式）からVN IDの数値部分を取り出す。</summary>
        public static int? ExtractVndbIdFromUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            var match = VndbIdRegex.Match(url);
            if (match.Success && int.TryParse(match.Groups[1].Value, out int id))
                return id;
            return null;
        }

        /// <summary>
        /// release API のレスポンスJSONを解析する。JSONとして不正、または results がない場合は null。
        /// </summary>
        public static VndbReleaseResponse ParseReleaseResponse(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;

            if (!Serialization.TryFromJson<VndbReleaseResponse>(json, out var parsed) ||
                parsed?.Results == null)
            {
                return null;
            }

            return parsed;
        }

        /// <summary>リリース一覧の外部リンクから批評空間のゲームIDを探す。</summary>
        public static int? FindErogameScapeId(VndbReleaseResponse response)
        {
            if (response?.Results == null) return null;

            foreach (var release in response.Results)
            {
                if (release?.ExtLinks == null) continue;

                foreach (var link in release.ExtLinks)
                {
                    if (string.IsNullOrEmpty(link?.Url)) continue;

                    var match = EgsUrlRegex.Match(link.Url);
                    if (match.Success && int.TryParse(match.Groups[1].Value, out int egsId))
                    {
                        return egsId;
                    }
                }
            }

            return null;
        }

        /// <summary>リリース名からバージョン番号（"1.02" など）を読み取る。表記がなければ null。</summary>
        public static string ExtractVersionFromTitle(string title)
        {
            if (string.IsNullOrEmpty(title)) return null;

            var match = TitleVersionRegex.Match(title);
            if (!match.Success) return null;

            return match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        }

        /// <summary>
        /// パッチリリース一覧（リリース日の降順）を要約する。パッチが1件もなければ null。
        /// </summary>
        public static VndbReleaseInfo SummarizePatchReleases(VndbReleaseResponse response)
        {
            if (response?.Results == null) return null;

            var releases = response.Results.Where(r => r != null).ToList();
            if (releases.Count == 0) return null;

            var info = new VndbReleaseInfo { PatchCount = releases.Count };

            // 降順なので、リリース名にバージョン表記がある最初のリリースが最新
            info.LatestPatchVersion = releases
                .Select(r => ExtractVersionFromTitle(r.Title) ?? ExtractVersionFromTitle(r.AltTitle))
                .FirstOrDefault(v => !string.IsNullOrEmpty(v));

            foreach (var release in releases)
            {
                if (DateTime.TryParseExact(release.Released, "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    info.LatestPatchDate = date;
                    break;
                }
            }

            return info;
        }

        /// <summary>
        /// VNDB release APIからextlinksを取得し、批評空間のゲームIDを返す。
        /// 見つからない場合や通信エラーの場合は null。
        /// </summary>
        public async Task<int?> GetErogameScapeIdAsync(int vndbId, CancellationToken ct = default)
        {
            // release APIでVNに紐づくリリースのextlinksを取得
            var requestBody =
                $"{{\"filters\":[\"vn\",\"=\",[\"id\",\"=\",\"v{vndbId}\"]],\"fields\":\"extlinks.url\",\"results\":100}}";

            _logger.Info($"VNDB release API呼び出し: v{vndbId}");

            var response = await PostReleaseQueryAsync(requestBody, $"VNDB v{vndbId}", ct);
            if (response == null) return null;

            var egsId = FindErogameScapeId(response);
            if (egsId.HasValue)
            {
                _logger.Info($"VNDB v{vndbId} → 批評空間ID {egsId.Value}");
            }
            else
            {
                _logger.Info($"VNDB v{vndbId}: 批評空間リンクなし（リリース{response.Results.Count}件）");
            }

            return egsId;
        }

        /// <summary>
        /// VNDB release APIからパッチリリース情報を取得する。
        /// パッチがない場合や通信エラーの場合は null。
        /// </summary>
        public async Task<VndbReleaseInfo> GetPatchReleasesAsync(int vndbId, CancellationToken ct = default)
        {
            // 公式のパッチリリースを新しい順に取得する。VNDBの「パッチ」には追加ディスクや
            // 有志の翻訳パッチも含まれるため official=true に絞る。
            // （release API に version 項目はない。指定すると 400 エラーになる）
            var requestBody =
                $"{{\"filters\":[\"and\",[\"vn\",\"=\",[\"id\",\"=\",\"v{vndbId}\"]],[\"patch\",\"=\",true],[\"official\",\"=\",true]],\"fields\":\"title,alttitle,released\",\"sort\":\"released\",\"reverse\":true,\"results\":10}}";

            _logger.Info($"VNDB patch release API呼び出し: v{vndbId}");

            var response = await PostReleaseQueryAsync(requestBody, $"VNDB v{vndbId} (patch)", ct);
            if (response == null) return null;

            var info = SummarizePatchReleases(response);
            if (info == null)
            {
                _logger.Info($"VNDB v{vndbId}: パッチリリースなし");
                return null;
            }

            _logger.Info($"VNDB v{vndbId}: パッチ{info.PatchCount}件, 最新ver={info.LatestPatchVersion ?? "不明"}, 日付={info.LatestPatchDate?.ToString("yyyy-MM-dd") ?? "不明"}");
            return info;
        }

        /// <summary>release API にクエリをPOSTし、解析済みのレスポンスを返す。失敗時は null。</summary>
        private async Task<VndbReleaseResponse> PostReleaseQueryAsync(
            string requestBody, string label, CancellationToken ct)
        {
            try
            {
                using (var response = await HttpRetry.SendAsync(
                    token => HttpClient.PostAsync(
                        ReleaseEndpoint,
                        new StringContent(requestBody, Encoding.UTF8, "application/json"),
                        token),
                    RateLimitAsync, _logger, label, ct))
                {
                    var body = await response.Content.ReadAsStringAsync();

                    if (!response.IsSuccessStatusCode)
                    {
                        _logger.Warn($"{label}: VNDB API エラー ({(int)response.StatusCode}): {body}");
                        return null;
                    }

                    var parsed = ParseReleaseResponse(body);
                    if (parsed == null)
                    {
                        _logger.Warn($"{label}: VNDB API のレスポンスを解析できませんでした");
                    }
                    return parsed;
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException) || !ct.IsCancellationRequested)
            {
                _logger.Warn($"{label}: VNDB API呼び出しエラー: {ex.Message}");
                return null;
            }
        }

        private async Task RateLimitAsync(CancellationToken ct)
        {
            TimeSpan delay;
            lock (_rateLimitLock)
            {
                var elapsed = DateTime.UtcNow - _lastRequestTime;
                var waitMs = elapsed.TotalMilliseconds < RateLimitMs
                    ? RateLimitMs - (int)elapsed.TotalMilliseconds
                    : 0;
                delay = waitMs > 0 ? TimeSpan.FromMilliseconds(waitMs) : TimeSpan.Zero;
                _lastRequestTime = DateTime.UtcNow + delay;
            }

            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, ct);
            }
        }
    }
}
