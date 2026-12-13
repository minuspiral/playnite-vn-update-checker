using VNUpdateChecker.Models;
using HtmlAgilityPack;
using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VNUpdateChecker.Services
{
    /// <summary>
    /// 批評空間（ErogameScape）のゲームページからパッチ情報を取得する。
    /// リクエスト間隔は2.5秒以上あけ、一時的なエラーはリトライする。
    /// </summary>
    public class ErogameScapeScraper
    {
        private static readonly HttpClient HttpClient;
        private static DateTime _lastRequestTime = DateTime.MinValue;
        private static readonly object _rateLimitLock = new object();
        private const int RateLimitMs = 2500;

        private readonly ILogger _logger;

        // "ver1.02" / "v1.2" のような接頭辞つき、または "1.0.3" のような3〜4区切りの数値。
        // "rev1.2" などの単語の一部や、より長い数値列の一部は拾わない。
        private static readonly Regex VersionRegex = new Regex(
            @"(?<![A-Za-z])(?:ver\.?\s*|v)(\d+\.\d+(?:\.\d+)*)|(?<![\d.])(\d+(?:\.\d+){2,3})(?!\.?\d)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex TimestampRegex = new Regex(
            @"(\d{4})年(\d{2})月(\d{2})日(\d{2})時(\d{2})分(\d{2})秒",
            RegexOptions.Compiled);

        // URLに使えるASCII文字だけを対象にする（URLの直後に空白なしで続く日本語の文章を巻き込まない）
        private static readonly Regex UrlRegex = new Regex(
            @"https?://[\x21-\x7E-[<>""']]+",
            RegexOptions.Compiled);

        private static readonly Regex PatchUserCountRegex = new Regex(
            @"他(\d+)人", RegexOptions.Compiled);

        static ErogameScapeScraper()
        {
            HttpClient = new HttpClient();
            // Cloudflare移行後、ブラウザを装ったUser-Agentでのアクセスは
            // JSチャレンジ(403)の対象になる。プラグイン自身の名前を正直に名乗る。
            var version = typeof(ErogameScapeScraper).Assembly.GetName().Version;
            HttpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
                $"VNUpdateChecker/{version.Major}.{version.Minor}.{version.Build}");
            HttpClient.Timeout = TimeSpan.FromSeconds(15);
        }

        /// <summary>批評空間のホスト名かどうか（新ドメインと、リダイレクトのみ残る旧ドメイン）</summary>
        public static bool IsErogameScapeHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            host = host.ToLowerInvariant();
            return host == "erogamescape.org" ||
                   host.EndsWith(".erogamescape.org") ||
                   host == "erogamescape.dyndns.org";
        }

        public ErogameScapeScraper(ILogger logger)
        {
            _logger = logger;
        }

        /// <summary>批評空間のゲームIDからゲームページのURLを組み立てる。</summary>
        public static string GetGameUrl(int gameId)
        {
            // 旧 erogamescape.dyndns.org は 301 リダイレクトのみのため新ドメインを直接指定する
            return $"https://erogamescape.org/~ap2/ero/toukei_kaiseki/game.php?game={gameId}";
        }

        /// <summary>批評空間のゲームページURL（game.php?game=XXX）からゲームIDを取り出す。</summary>
        public static int? ExtractGameIdFromUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;

            var match = Regex.Match(url, @"game\.php\?game=(\d+)");
            if (match.Success && int.TryParse(match.Groups[1].Value, out int id))
            {
                return id;
            }
            return null;
        }

        /// <summary>
        /// コメント本文からバージョン番号を読み取る。複数ある場合は最も新しいものを返す。なければ null。
        /// 全角の英数字は半角として扱い、URL内の数値や "2015.03.27" のような日付は対象外とする。
        /// </summary>
        public static string ExtractVersion(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;

            // 全角英数字・全角ピリオドを半角に揃え、URLを取り除いてから探す
            var cleaned = UrlRegex.Replace(text.Normalize(NormalizationForm.FormKC), " ");

            string best = null;
            foreach (Match m in VersionRegex.Matches(cleaned))
            {
                bool prefixed = m.Groups[1].Success;
                var version = prefixed ? m.Groups[1].Value : m.Groups[2].Value;

                // 接頭辞なしの "2015.03.27" は日付とみなす
                if (!prefixed && LooksLikeDate(version)) continue;

                if (best == null || UpdateCheckService.CompareVersions(version, best) > 0)
                {
                    best = version;
                }
            }

            return best;
        }

        private static bool LooksLikeDate(string version)
        {
            var first = version.Split('.')[0];
            return first.Length == 4 && int.TryParse(first, out int year) && year >= 1980 && year <= 2100;
        }

        /// <summary>
        /// ゲームページを取得してパッチ情報を解析する。
        /// 通信や解析に失敗した場合は例外を投げず、<see cref="ScrapingResult.Error"/> にメッセージを設定して返す。
        /// </summary>
        public async Task<ScrapingResult> ScrapeGamePageAsync(int gameId, CancellationToken ct = default)
        {
            var result = new ScrapingResult { GameId = gameId };

            try
            {
                var url = GetGameUrl(gameId);
                _logger.Info($"批評空間ページ取得中: {url}");

                string html;
                using (var response = await HttpRetry.SendAsync(
                    token => HttpClient.GetAsync(url, token),
                    RateLimitAsync, _logger, $"批評空間 game={gameId}", ct))
                {
                    if (response.Headers.Contains("cf-mitigated"))
                    {
                        throw new HttpRequestException(
                            $"批評空間へのアクセスがCloudflareにブロックされました (HTTP {(int)response.StatusCode})");
                    }
                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        _logger.Warn($"批評空間にゲームID {gameId} のページがありません (HTTP 404)");
                        result.Error = $"批評空間にゲームID {gameId} のページがありません。批評空間IDを確認してください";
                        return result;
                    }
                    response.EnsureSuccessStatusCode();

                    html = await response.Content.ReadAsStringAsync();
                }

                ParseGamePage(html, result);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.Warn($"批評空間スクレイピング: タイムアウト (game={gameId})");
                result.Error = "批評空間への接続がタイムアウトしました";
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _logger.Error(ex, $"批評空間スクレイピングエラー (game={gameId})");
                result.Error = ex.Message;
            }

            return result;
        }

        /// <summary>
        /// ゲームページのHTMLを解析して結果に書き込む。
        /// HTML構造が想定と違う箇所は警告ログを残し、取得できた範囲で結果を返す。
        /// </summary>
        public void ParseGamePage(string html, ScrapingResult result)
        {
            var gameId = result.GameId;
            var doc = new HtmlDocument();
            doc.LoadHtml(html ?? "");

            // 公式サイトURL抽出（game_OHP → brand_OHP フォールバック）
            // ページ全体から取得するのでパッチセクションの有無に関係なく取得
            var ohpLink = doc.DocumentNode.SelectSingleNode("//a[text()='game_OHP']");
            if (ohpLink != null)
            {
                result.OfficialSiteUrl = ohpLink.GetAttributeValue("href", null);
            }
            if (string.IsNullOrEmpty(result.OfficialSiteUrl))
            {
                var brandLink = doc.DocumentNode.SelectSingleNode("//a[text()='brand_OHP']");
                if (brandLink != null)
                {
                    result.OfficialSiteUrl = brandLink.GetAttributeValue("href", null);
                }
            }

            if (string.IsNullOrEmpty(result.OfficialSiteUrl))
            {
                _logger.Debug($"ゲーム {gameId}: 公式サイトのリンクなし");
            }
            else if (!UrlLauncher.TryGetHttpUri(result.OfficialSiteUrl, out _))
            {
                _logger.Warn($"ゲーム {gameId}: 公式サイトのURLが http/https ではないため無視します: {result.OfficialSiteUrl}");
                result.OfficialSiteUrl = null;
            }

            var patchDiv = doc.DocumentNode.SelectSingleNode("//div[@id='patch_information']");
            if (patchDiv == null)
            {
                result.HasPatchSection = false;

                // パッチ情報がないゲームでは正常。ただしゲームページ自体の目印も見つからない場合は
                // HTML構造の変更や、ゲームページ以外の応答（メンテナンス画面等）の可能性がある。
                // その場合に「パッチ情報なし」と記録すると既存の状態を上書きしてしまうため、エラーとして扱う。
                if (doc.DocumentNode.SelectSingleNode(
                        "//*[@id='soft-title' or @id='links' or @id='bottom_inter_links_main']") == null)
                {
                    _logger.Warn($"ゲーム {gameId}: ゲームページの目印が見つかりません。" +
                                 $"批評空間のHTML構造が変わった可能性があります (HTML {html?.Length ?? 0}文字)");
                    result.Error = "批評空間のページを認識できませんでした（ページ構造が変わった可能性があります）";
                }
                else
                {
                    _logger.Info($"ゲーム {gameId}: パッチセクションなし");
                }
                return;
            }

            result.HasPatchSection = true;

            var mainDiv = patchDiv.SelectSingleNode(".//div[@id='patch_information_main']");
            if (mainDiv != null)
            {
                var boldRedSpan = mainDiv.SelectSingleNode(".//span[contains(@class,'bold') and contains(@class,'red')]");
                result.HasPatchIndicator = boldRedSpan != null &&
                    boldRedSpan.InnerText.Contains("修正ファイルがあります");

                // 登録ユーザー数を抽出（"登録ユーザー : name1 , name2 , 他XX人"）
                // コメント一覧も patch_information_main の中にあるため、コメント本文のカンマや
                // 「他○人」を数えないよう、コメント部分を除いたテキストで判定する。
                var summaryNode = mainDiv.CloneNode(true);
                summaryNode.SelectSingleNode(".//div[@id='patch_information_comments']")?.Remove();
                var mainText = HtmlEntity.DeEntitize(summaryNode.InnerText);
                var userCountMatch = PatchUserCountRegex.Match(mainText);
                if (userCountMatch.Success && int.TryParse(userCountMatch.Groups[1].Value, out int otherCount))
                {
                    // "他XX人" の前にカンマ区切りで名前が列挙されている
                    var regUserIdx = mainText.IndexOf("登録ユーザー");
                    if (regUserIdx >= 0)
                    {
                        var afterLabel = mainText.Substring(regUserIdx);
                        var commaCount = afterLabel.Split(',').Length - 1;
                        result.PatchRegisteredUserCount = commaCount + otherCount;
                    }
                    else
                    {
                        result.PatchRegisteredUserCount = otherCount;
                    }
                }
                else if (mainText.Contains("登録ユーザー"))
                {
                    // "他XX人"がない場合（少人数）→ カンマ区切りの名前を数える
                    var regUserIdx = mainText.IndexOf("登録ユーザー");
                    if (regUserIdx >= 0)
                    {
                        var afterLabel = mainText.Substring(regUserIdx);
                        var names = afterLabel.Split(',');
                        result.PatchRegisteredUserCount = names.Length;
                    }
                }
                else
                {
                    _logger.Debug($"ゲーム {gameId}: 登録ユーザーの表示なし");
                }
            }
            else
            {
                _logger.Warn($"ゲーム {gameId}: patch_information_main が見つかりません。" +
                             "批評空間のHTML構造が変わった可能性があります");
            }

            var commentDivs = patchDiv.SelectNodes(
                ".//div[contains(concat(' ',normalize-space(@class),' '),' pov_c_comment ')]");
            int skipped = 0;
            if (commentDivs != null)
            {
                foreach (var commentDiv in commentDivs)
                {
                    var patch = ParseComment(commentDiv);
                    if (patch != null)
                    {
                        result.Patches.Add(patch);
                    }
                    else
                    {
                        skipped++;
                    }
                }
            }
            else
            {
                _logger.Debug($"ゲーム {gameId}: パッチコメントなし");
            }

            if (skipped > 0)
            {
                _logger.Warn($"ゲーム {gameId}: {skipped}件のコメントを解析できませんでした");
            }

            result.CommentCount = result.Patches.Count;
            _logger.Info($"ゲーム {gameId}: パッチセクションあり, 修正ファイル表示={result.HasPatchIndicator}, " +
                         $"コメント数={result.CommentCount}, 登録ユーザー={result.PatchRegisteredUserCount}人, " +
                         $"バージョン記載={result.Patches.Count(p => !string.IsNullOrEmpty(p.Version))}件");
        }

        private PatchInfo ParseComment(HtmlNode commentDiv)
        {
            try
            {
                var patch = new PatchInfo();

                var bodyDiv = commentDiv.SelectSingleNode(".//div[contains(@class,'pov_c_body')]");
                if (bodyDiv == null)
                {
                    _logger.Debug("コメント解析: pov_c_body が見つからないコメントをスキップ");
                    return null;
                }

                var rawText = HtmlEntity.DeEntitize(bodyDiv.InnerText).Trim();
                var rawHtml = bodyDiv.InnerHtml;
                patch.RawComment = rawText;

                // Rating抽出 (A/B/C等、先頭のspan.red.boldの内容)
                var ratingSpan = bodyDiv.SelectSingleNode(".//span[contains(@class,'red') and contains(@class,'bold')]");
                if (ratingSpan != null)
                {
                    patch.Rating = ratingSpan.InnerText.Trim();
                }

                // バージョン番号抽出
                patch.Version = ExtractVersion(rawText);

                // URL抽出（HTML中では & が &amp; になっているため元に戻す）
                var urlMatches = UrlRegex.Matches(rawHtml);
                foreach (Match m in urlMatches)
                {
                    var url = HtmlEntity.DeEntitize(m.Value).TrimEnd(')', '"', '\'', ';', '。', '、');
                    if (!patch.Urls.Contains(url))
                    {
                        patch.Urls.Add(url);
                    }
                }

                // href属性からもURL抽出
                var links = bodyDiv.SelectNodes(".//a[@href]");
                if (links != null)
                {
                    foreach (var link in links)
                    {
                        var href = HtmlEntity.DeEntitize(link.GetAttributeValue("href", ""));
                        if (UrlLauncher.TryGetHttpUri(href, out _) && !patch.Urls.Contains(href))
                        {
                            patch.Urls.Add(href);
                        }
                    }
                }

                // フッターからタイムスタンプと投稿者を抽出
                var footerDiv = commentDiv.SelectSingleNode(".//div[contains(@class,'pov_c_footer')]");
                if (footerDiv == null)
                {
                    _logger.Debug("コメント解析: pov_c_footer が見つかりません（投稿日時・投稿者は不明）");
                }
                if (footerDiv != null)
                {
                    var footerText = HtmlEntity.DeEntitize(footerDiv.InnerText).Trim();
                    var tsMatch = TimestampRegex.Match(footerText);
                    if (!tsMatch.Success)
                    {
                        _logger.Debug($"コメント解析: 投稿日時を読み取れません: {footerText}");
                    }
                    if (tsMatch.Success)
                    {
                        try
                        {
                            patch.Timestamp = new DateTime(
                                int.Parse(tsMatch.Groups[1].Value),
                                int.Parse(tsMatch.Groups[2].Value),
                                int.Parse(tsMatch.Groups[3].Value),
                                int.Parse(tsMatch.Groups[4].Value),
                                int.Parse(tsMatch.Groups[5].Value),
                                int.Parse(tsMatch.Groups[6].Value));
                        }
                        catch (Exception ex)
                        {
                            _logger.Warn($"タイムスタンプ解析エラー: {ex.Message}");
                        }
                    }

                    // 投稿者名はユーザーページへのリンク。見つからなければタイムスタンプの後のテキストを使う
                    // （フッターには「[投票] [ネタバレ]」のリンクも続くため、テキスト全体は使わない）
                    var authorLink = footerDiv.SelectSingleNode(".//a[contains(@href,'user_game.php')]");
                    if (authorLink != null)
                    {
                        var author = HtmlEntity.DeEntitize(authorLink.InnerText).Trim();
                        if (!string.IsNullOrEmpty(author))
                        {
                            patch.Author = author;
                        }
                    }
                    else if (tsMatch.Success)
                    {
                        var afterTs = footerText.Substring(tsMatch.Index + tsMatch.Length).Trim();
                        var voteIdx = afterTs.IndexOf('[');
                        if (voteIdx >= 0) afterTs = afterTs.Substring(0, voteIdx).Trim();
                        if (!string.IsNullOrEmpty(afterTs))
                        {
                            patch.Author = afterTs;
                        }
                    }
                }

                return patch;
            }
            catch (Exception ex)
            {
                _logger.Warn($"コメント解析エラー: {ex.Message}");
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

    /// <summary>ゲームページ1件のスクレイピング結果</summary>
    public class ScrapingResult
    {
        /// <summary>批評空間のゲームID</summary>
        public int GameId { get; set; }

        /// <summary>「修正ファイルの情報」セクションがページにあるか</summary>
        public bool HasPatchSection { get; set; }

        /// <summary>「多分修正ファイルがあります。」の表示があるか</summary>
        public bool HasPatchIndicator { get; set; }

        /// <summary>パッチに関するコメント一覧</summary>
        public List<PatchInfo> Patches { get; set; } = new List<PatchInfo>();

        /// <summary>解析できたコメントの数</summary>
        public int CommentCount { get; set; }

        /// <summary>修正ファイルありとして登録したユーザー数</summary>
        public int PatchRegisteredUserCount { get; set; }

        /// <summary>公式サイトのURL（http/https のみ。なければ null）</summary>
        public string OfficialSiteUrl { get; set; }

        /// <summary>通信・解析エラーのメッセージ（成功時は null）</summary>
        public string Error { get; set; }
    }
}
