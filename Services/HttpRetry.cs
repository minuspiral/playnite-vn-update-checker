using Playnite.SDK;
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace VNUpdateChecker.Services
{
    /// <summary>
    /// 一時的なネットワークエラーに対するリトライ（指数バックオフ）。
    /// </summary>
    public static class HttpRetry
    {
        /// <summary>最大試行回数（初回を含む）</summary>
        public const int MaxAttempts = 3;

        private const int BaseDelayMs = 2000;

        /// <summary>
        /// リクエストを送信し、一時的な失敗（接続エラー、タイムアウト、HTTP 5xx/408/429）の場合は
        /// 2秒、4秒と待ち時間を伸ばしながら再試行する。最後の試行の結果（レスポンスまたは例外）は
        /// そのまま呼び出し元に返す。Cloudflareのチャレンジ応答はリトライしても通らないため対象外。
        /// </summary>
        /// <param name="send">1回分のリクエストを送信する処理。試行ごとに新しいリクエストを作ること。</param>
        /// <param name="beforeAttempt">各試行の直前に呼ぶ処理（レート制限の待機）。</param>
        /// <param name="logger">ロガー</param>
        /// <param name="label">ログ用のリクエスト名</param>
        /// <param name="ct">キャンセルトークン</param>
        public static async Task<HttpResponseMessage> SendAsync(
            Func<CancellationToken, Task<HttpResponseMessage>> send,
            Func<CancellationToken, Task> beforeAttempt,
            ILogger logger,
            string label,
            CancellationToken ct)
        {
            for (int attempt = 1; ; attempt++)
            {
                if (beforeAttempt != null)
                {
                    await beforeAttempt(ct).ConfigureAwait(false);
                }

                string failure;
                try
                {
                    var response = await send(ct).ConfigureAwait(false);
                    if (attempt >= MaxAttempts || !IsTransientStatus(response))
                    {
                        return response;
                    }

                    failure = $"HTTP {(int)response.StatusCode}";
                    response.Dispose();
                }
                catch (HttpRequestException ex) when (attempt < MaxAttempts)
                {
                    failure = ex.InnerException?.Message ?? ex.Message;
                }
                catch (TaskCanceledException) when (attempt < MaxAttempts && !ct.IsCancellationRequested)
                {
                    // ユーザーによるキャンセルではなくHttpClientのタイムアウト
                    failure = "タイムアウト";
                }

                var delayMs = BaseDelayMs * (1 << (attempt - 1));
                logger?.Warn($"{label}: 一時的なエラー ({failure})。{delayMs / 1000}秒後に再試行します ({attempt}/{MaxAttempts - 1})");
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }

        private static bool IsTransientStatus(HttpResponseMessage response)
        {
            if (response.Headers.Contains("cf-mitigated")) return false;

            var code = (int)response.StatusCode;
            return code >= 500 || code == 408 || code == 429;
        }
    }
}
