using Playnite.SDK;
using System;
using System.Diagnostics;

namespace VNUpdateChecker.Services
{
    /// <summary>
    /// URLを既定のブラウザで開く。URLは批評空間のページやPlayniteのリンク欄など外部由来のため、
    /// シェル実行する前に必ず http/https であることを検証する。
    /// </summary>
    public static class UrlLauncher
    {
        private static readonly ILogger Logger = LogManager.GetLogger();

        /// <summary>http/https の絶対URLとして解釈できる場合にそのUriを返す。</summary>
        public static bool TryGetHttpUri(string url, out Uri uri)
        {
            uri = null;
            if (string.IsNullOrWhiteSpace(url)) return false;

            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed)) return false;
            if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;

            uri = parsed;
            return true;
        }

        /// <summary>http/https のURLをブラウザで開く。開けた場合は true。</summary>
        public static bool OpenHttpUrl(string url)
        {
            if (!TryGetHttpUri(url, out var uri))
            {
                Logger.Warn($"http/https ではないURLのため開きません: {url}");
                return false;
            }

            return Start(uri);
        }

        /// <summary>批評空間のURLをブラウザで開く。批評空間以外のホストは開かない。</summary>
        public static bool OpenErogameScapeUrl(string url)
        {
            if (!TryGetHttpUri(url, out var uri) || !ErogameScapeScraper.IsErogameScapeHost(uri.Host))
            {
                Logger.Warn($"批評空間のURLではないため開きません: {url}");
                return false;
            }

            return Start(uri);
        }

        private static bool Start(Uri uri)
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn($"URLを開けませんでした ({uri.AbsoluteUri}): {ex.Message}");
                return false;
            }
        }
    }
}
