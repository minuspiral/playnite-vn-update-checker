using VNUpdateChecker.Models;
using VNUpdateChecker.Services;
using VNUpdateChecker.Views;
using Playnite.SDK;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace VNUpdateChecker
{
    public class VNUpdateCheckerPlugin : GenericPlugin
    {
        private static readonly ILogger Logger = LogManager.GetLogger();

        private const string TagPrefix = "[パッチ] ";
        private const string TagUpdateAvailable = TagPrefix + "更新あり";
        private const string TagUpToDate = TagPrefix + "最新";
        private const string TagPatchExists = TagPrefix + "修正ファイルあり";
        private const string TagNoPatch = TagPrefix + "パッチ情報なし";
        private const string TagFirstCheck = TagPrefix + "初回チェック";

        public override Guid Id { get; } = Guid.Parse("ca82b74c-7220-412a-bce1-94f176482728");

        private VNUpdateCheckerSettings Settings { get; set; }
        private UpdateCheckService _checkService;

        public VNUpdateCheckerPlugin(IPlayniteAPI api) : base(api)
        {
            Settings = new VNUpdateCheckerSettings(this);
            _checkService = new UpdateCheckService(api, Logger, () => Settings);
        }

        public override IEnumerable<MainMenuItem> GetMainMenuItems(GetMainMenuItemsArgs args)
        {
            yield return new MainMenuItem
            {
                Description = "全ゲームのパッチ情報をチェック",
                MenuSection = "@VN Update Checker",
                Action = _ => CheckAllGames()
            };

            yield return new MainMenuItem
            {
                Description = "キャッシュをクリア",
                MenuSection = "@VN Update Checker",
                Action = _ => ClearCache()
            };

            yield return new MainMenuItem
            {
                Description = "プラグインが付けたタグ・ノートを削除",
                MenuSection = "@VN Update Checker",
                Action = _ => RemovePluginMetadata()
            };
        }

        public override IEnumerable<GameMenuItem> GetGameMenuItems(GetGameMenuItemsArgs args)
        {
            yield return new GameMenuItem
            {
                Description = "パッチ情報をチェック",
                MenuSection = "VN Update Checker",
                Action = menuArgs => CheckSelectedGames(menuArgs.Games)
            };

            yield return new GameMenuItem
            {
                Description = "批評空間IDを手動設定",
                MenuSection = "VN Update Checker",
                Action = menuArgs => SetErogameScapeId(menuArgs.Games)
            };

            yield return new GameMenuItem
            {
                Description = "パッチ適用済みにする",
                MenuSection = "VN Update Checker",
                Action = menuArgs => AcknowledgeGames(menuArgs.Games)
            };
        }

        public override ISettings GetSettings(bool firstRunSettings)
        {
            return Settings;
        }

        public override UserControl GetSettingsView(bool firstRunView)
        {
            return new VNUpdateCheckerSettingsView();
        }

        private const int BatchWarningThreshold = 50;

        private void CheckAllGames()
        {
            var games = PlayniteApi.Database.Games
                .Where(g => _checkService.GetErogameScapeId(g) != null || HasVndbLink(g))
                .ToList();

            if (games.Count == 0)
            {
                PlayniteApi.Dialogs.ShowMessage(
                    "批評空間またはVNDBのリンクが登録されたゲームがありません。\n\nゲームの編集画面で「リンク」にURLを追加してください。",
                    "VN Update Checker");
                return;
            }

            if (games.Count >= BatchWarningThreshold)
            {
                var estimateMinutes = (int)Math.Ceiling(games.Count * 2.5 / 60.0);
                var confirm = PlayniteApi.Dialogs.ShowMessage(
                    $"{games.Count}件のゲームをチェックします。\n" +
                    $"サーバー負荷軽減のため約{estimateMinutes}分かかります。\n\n続行しますか？",
                    "VN Update Checker",
                    MessageBoxButton.YesNo);
                if (confirm != MessageBoxResult.Yes) return;
            }

            RunCheckWithProgress(games);
        }

        private static bool HasVndbLink(Game game)
        {
            return game.Links != null && game.Links.Any(l => l.Url != null && l.Url.Contains("vndb.org/v"));
        }

        private void CheckSelectedGames(List<Game> games)
        {
            if (games == null || games.Count == 0) return;
            RunCheckWithProgress(games);
        }

        private void RunCheckWithProgress(List<Game> games)
        {
            List<CheckResult> results = null;

            PlayniteApi.Dialogs.ActivateGlobalProgress(args =>
            {
                args.ProgressMaxValue = games.Count;
                args.CurrentProgressValue = 0;

                try
                {
                    results = Task.Run(() => _checkService.CheckAllGamesAsync(
                        games,
                        (current, total) =>
                        {
                            args.CurrentProgressValue = current;
                            var name = current > 0 && current <= games.Count
                                ? games[current - 1]?.Name
                                : null;
                            args.Text = $"チェック中... ({current}/{total}) {name}";
                        },
                        args.CancelToken)).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    Logger.Info("チェックがキャンセルされました");
                }
            },
            new GlobalProgressOptions("パッチ情報をチェック中...", true)
            {
                IsIndeterminate = false
            });

            if (results != null && results.Count > 0)
            {
                Settings.Save();
                ApplyResultsToGames(results);
                ShowResults(results);
            }
        }

        #region タグ・ノート更新

        private void ApplyResultsToGames(List<CheckResult> results)
        {
            using (PlayniteApi.Database.BufferedUpdate())
            {
                foreach (var result in results)
                {
                    // チェックできなかった場合（通信エラー、批評空間ID未設定）は、
                    // 前回までのタグ・ノートをそのまま残す
                    if (result.Outcome == CheckOutcome.Error ||
                        result.Outcome == CheckOutcome.NoErogameScapeId)
                    {
                        continue;
                    }

                    try
                    {
                        var game = PlayniteApi.Database.Games.Get(result.PlayniteGameId);
                        if (game == null) continue;

                        UpdateGameTags(game, result);

                        // キャッシュから復元した結果にはパッチコメントが含まれないため、
                        // 前回実際にチェックしたときのノートを上書きしない
                        if (!result.FromCache)
                        {
                            UpdateGameNotes(game, result);
                        }

                        PlayniteApi.Database.Games.Update(game);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"メタデータ更新エラー ({result.GameName}): {ex.Message}");
                    }
                }
            }
        }

        private void UpdateGameTags(Game game, CheckResult result)
        {
            // 既存のEUCタグを削除
            if (game.TagIds != null)
            {
                var eucTagIds = game.TagIds
                    .Where(id =>
                    {
                        var tag = PlayniteApi.Database.Tags.Get(id);
                        return tag?.Name != null && tag.Name.StartsWith(TagPrefix);
                    }).ToList();

                foreach (var tagId in eucTagIds)
                {
                    game.TagIds.Remove(tagId);
                }
            }

            // 新しいタグを付与
            var tagName = GetTagNameForOutcome(result);
            if (tagName == null) return;

            var newTagId = GetOrCreateTag(tagName);
            if (game.TagIds == null)
            {
                game.TagIds = new List<Guid>();
            }
            if (!game.TagIds.Contains(newTagId))
            {
                game.TagIds.Add(newTagId);
            }
        }

        private string GetTagNameForOutcome(CheckResult result)
        {
            switch (result.Outcome)
            {
                case CheckOutcome.UpdateAvailable:
                    return TagUpdateAvailable;
                case CheckOutcome.NewPatchComments:
                    return TagUpdateAvailable;
                case CheckOutcome.UpToDate:
                    return result.HasPatchIndicator ? TagPatchExists : TagUpToDate;
                case CheckOutcome.FirstCheck:
                    return result.HasPatchIndicator ? TagPatchExists : TagFirstCheck;
                case CheckOutcome.NoPatchSection:
                    return TagNoPatch;
                default:
                    return null;
            }
        }

        private Guid GetOrCreateTag(string tagName)
        {
            var existing = PlayniteApi.Database.Tags.FirstOrDefault(t => t.Name == tagName);
            if (existing != null) return existing.Id;

            var newTag = new Tag(tagName);
            PlayniteApi.Database.Tags.Add(newTag);
            return newTag.Id;
        }

        private void UpdateGameNotes(Game game, CheckResult result)
        {
            // EUCセクションを構築
            var sb = new StringBuilder();
            sb.AppendLine(NotesSection.StartMarker);
            sb.AppendLine($"チェック日時: {DateTime.Now:yyyy/MM/dd HH:mm}");

            if (!string.IsNullOrEmpty(result.LocalVersion))
                sb.AppendLine($"ローカルver: {result.LocalVersion}");
            if (result.LocalPatchFileCount > 0)
                sb.AppendLine($"ローカルパッチファイル: {result.LocalPatchFileCount}個");
            if (!string.IsNullOrEmpty(result.LatestVersion))
                sb.AppendLine($"最新ver: {result.LatestVersion}");
            if (result.HasPatchIndicator)
                sb.AppendLine("修正ファイルあり");
            if (result.PatchRegisteredUserCount > 0)
                sb.AppendLine($"パッチ確認者: {result.PatchRegisteredUserCount}人");

            if (result.NewPatches != null && result.NewPatches.Count > 0)
            {
                sb.AppendLine();
                var latest = result.NewPatches
                    .OrderByDescending(p => p.Timestamp ?? DateTime.MinValue)
                    .First();
                sb.AppendLine($"最新パッチ: {latest.Timestamp?.ToString("yyyy/MM/dd") ?? "日時不明"}");
                if (!string.IsNullOrEmpty(latest.Version))
                    sb.AppendLine($"  ver.{latest.Version}");
                if (latest.Urls.Count > 0)
                    sb.AppendLine($"  URL: {latest.Urls[0]}");
            }

            sb.Append(NotesSection.EndMarker);

            // 既存ノートのセクションを置換（なければ末尾に追加）
            game.Notes = NotesSection.Upsert(game.Notes, sb.ToString());
        }

        /// <summary>
        /// プラグインが付けたタグ（「[パッチ] 」で始まるもの）とノート内のセクションを全ゲームから削除する。
        /// アンインストール前の後片付け用。チェック履歴や批評空間IDの設定は残す。
        /// </summary>
        private void RemovePluginMetadata()
        {
            var pluginTags = PlayniteApi.Database.Tags
                .Where(t => t.Name != null && t.Name.StartsWith(TagPrefix))
                .ToList();
            var pluginTagIds = new HashSet<Guid>(pluginTags.Select(t => t.Id));

            var targets = PlayniteApi.Database.Games
                .Where(g => (g.TagIds != null && g.TagIds.Any(id => pluginTagIds.Contains(id))) ||
                            NotesSection.Contains(g.Notes))
                .ToList();

            if (targets.Count == 0 && pluginTags.Count == 0)
            {
                PlayniteApi.Dialogs.ShowMessage(
                    "削除対象のタグ・ノートはありません。", "VN Update Checker");
                return;
            }

            var confirm = PlayniteApi.Dialogs.ShowMessage(
                $"{targets.Count}件のゲームから、このプラグインが付けたタグ（「{TagPrefix.Trim()}」で始まるもの）と" +
                "ノート内の「VN Update Checker」セクションを削除します。\n" +
                "ノートの他の部分、チェック履歴、批評空間IDの設定は残ります。\n\n" +
                "この操作は元に戻せません。続行しますか？",
                "タグ・ノートの削除",
                MessageBoxButton.YesNo);
            if (confirm != MessageBoxResult.Yes) return;

            int updated = 0;
            int failed = 0;

            using (PlayniteApi.Database.BufferedUpdate())
            {
                foreach (var game in targets)
                {
                    try
                    {
                        bool changed = false;

                        if (game.TagIds != null && game.TagIds.RemoveAll(id => pluginTagIds.Contains(id)) > 0)
                        {
                            changed = true;
                        }

                        if (NotesSection.Contains(game.Notes))
                        {
                            game.Notes = NotesSection.Remove(game.Notes);
                            changed = true;
                        }

                        if (changed)
                        {
                            PlayniteApi.Database.Games.Update(game);
                            updated++;
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Logger.Warn($"タグ・ノート削除エラー ({game.Name}): {ex.Message}");
                    }
                }

                // 失敗したゲームにタグが残っている場合に備え、タグ定義の削除は全件成功時のみ行う
                if (failed == 0)
                {
                    foreach (var tag in pluginTags)
                    {
                        try
                        {
                            PlayniteApi.Database.Tags.Remove(tag.Id);
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn($"タグ定義の削除エラー ({tag.Name}): {ex.Message}");
                        }
                    }
                }
            }

            Logger.Info($"タグ・ノート削除: {updated}件更新, {failed}件失敗");
            PlayniteApi.Dialogs.ShowMessage(
                failed == 0
                    ? $"{updated}件のゲームからタグ・ノートを削除しました。"
                    : $"{updated}件のゲームからタグ・ノートを削除しました。{failed}件は失敗しました（詳細はログを確認してください）。",
                "VN Update Checker");
        }

        #endregion

        private void ShowResults(List<CheckResult> results)
        {
            var viewModels = results.Select(r => new CheckResultViewModel(r, vm =>
            {
                AcknowledgeGame(vm.PlayniteGameId, vm.Result.LatestVersion);
            })).ToList();

            PlayniteApi.MainView.UIDispatcher.Invoke(() =>
            {
                if (viewModels.Count == 1)
                {
                    ShowSingleGameResult(viewModels[0]);
                }
                else
                {
                    ShowMultiGameResults(viewModels);
                }
            });
        }

        private void ShowSingleGameResult(CheckResultViewModel vm)
        {
            var window = PlayniteApi.Dialogs.CreateWindow(new WindowCreationOptions
            {
                ShowMinimizeButton = false,
                ShowMaximizeButton = false
            });
            window.Title = $"パッチ情報 - {vm.GameName}";
            window.Content = new SingleGameResultView(vm);
            window.SizeToContent = SizeToContent.Height;
            window.Width = 480;
            window.MaxHeight = 600;
            window.Owner = Application.Current.MainWindow;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            window.ShowDialog();
        }

        private void ShowMultiGameResults(List<CheckResultViewModel> viewModels)
        {
            var window = PlayniteApi.Dialogs.CreateWindow(new WindowCreationOptions
            {
                ShowMinimizeButton = false,
                ShowMaximizeButton = true
            });
            window.Title = "パッチ情報チェック結果";
            window.Content = new UpdateResultsView(viewModels);
            window.Width = 900;
            window.Height = 650;
            window.Owner = Application.Current.MainWindow;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            window.ShowDialog();
        }

        private void SetErogameScapeId(List<Game> games)
        {
            if (games == null || games.Count == 0) return;
            var game = games.First();

            var currentId = _checkService.GetErogameScapeId(game);
            var input = PlayniteApi.Dialogs.SelectString(
                $"「{game.Name}」の批評空間ゲームIDを入力してください。\n\n" +
                "例: game.php?game=35825 のURLの場合は「35825」と入力（URLの貼り付けも可）",
                "批評空間ID設定",
                currentId?.ToString() ?? "");

            if (input.Result && !string.IsNullOrWhiteSpace(input.SelectedString))
            {
                // 数値のIDのほか、ゲームページのURLを貼り付けても受け付ける
                var text = input.SelectedString.Trim();
                int id;
                if (!int.TryParse(text, out id))
                {
                    id = ErogameScapeScraper.ExtractGameIdFromUrl(text) ?? 0;
                }

                if (id > 0)
                {
                    Settings.ManualGameMappings[game.Id.ToString()] = id;
                    Settings.Save();
                    PlayniteApi.Dialogs.ShowMessage(
                        $"「{game.Name}」に批評空間ID {id} を設定しました。",
                        "VN Update Checker");
                }
                else
                {
                    PlayniteApi.Dialogs.ShowMessage(
                        "無効なIDです。1以上の数値、またはゲームページのURLを入力してください。",
                        "VN Update Checker");
                }
            }
        }

        private void AcknowledgeGames(List<Game> games)
        {
            if (games == null) return;

            int acknowledged = 0;
            int skipped = 0;

            foreach (var game in games)
            {
                var key = game.Id.ToString();
                Settings.GameStatuses.TryGetValue(key, out var status);

                // 一度もチェックしていない、またはパッチ情報がないゲームは対象外
                if (status == null || !status.HasPatches)
                {
                    skipped++;
                    continue;
                }

                if (!string.IsNullOrEmpty(status.LatestKnownVersion))
                {
                    status.AcknowledgedVersion = status.LatestKnownVersion;
                }
                status.AcknowledgedCommentCount = status.KnownCommentCount;
                status.LastOutcome = CheckOutcome.UpToDate;

                // タグを更新（HasPatchIndicatorをstatusから復元）。
                // ノートはチェック時の内容（バージョン、最新パッチ）を残すため書き換えない
                UpdateGameTags(game, new CheckResult
                {
                    Outcome = CheckOutcome.UpToDate,
                    HasPatchIndicator = status.HasPatchIndicator
                });
                PlayniteApi.Database.Games.Update(game);
                acknowledged++;
            }

            Settings.Save();

            var message = acknowledged > 0
                ? $"{acknowledged}件のゲームのパッチを適用済みにしました。"
                : "適用済みにできるゲームがありませんでした。";
            if (skipped > 0)
            {
                message += $"\n（{skipped}件は未チェックまたはパッチ情報がないため対象外）";
            }
            PlayniteApi.Dialogs.ShowMessage(message, "VN Update Checker");
        }

        private void AcknowledgeGame(Guid gameId, string version)
        {
            var key = gameId.ToString();
            Settings.GameStatuses.TryGetValue(key, out var status);
            if (status != null)
            {
                status.AcknowledgedVersion = !string.IsNullOrEmpty(version) ? version : status.LatestKnownVersion;
                status.AcknowledgedCommentCount = status.KnownCommentCount;
                status.LastOutcome = CheckOutcome.UpToDate;
                Settings.Save();
            }

            // タグを更新（HasPatchIndicatorをstatusから復元）。
            // ノートはチェック時の内容（バージョン、最新パッチ）を残すため書き換えない
            var game = PlayniteApi.Database.Games.Get(gameId);
            if (game != null)
            {
                UpdateGameTags(game, new CheckResult
                {
                    Outcome = CheckOutcome.UpToDate,
                    HasPatchIndicator = status?.HasPatchIndicator ?? false
                });
                PlayniteApi.Database.Games.Update(game);
            }
        }

        private void ClearCache()
        {
            var result = PlayniteApi.Dialogs.ShowMessage(
                "すべてのゲームのチェックキャッシュをクリアしますか？\n次回チェック時にすべてのゲームが再チェックされます。",
                "キャッシュクリア",
                MessageBoxButton.YesNo);

            if (result == MessageBoxResult.Yes)
            {
                foreach (var status in Settings.GameStatuses.Values)
                {
                    status.LastChecked = null;
                }
                Settings.Save();
                PlayniteApi.Dialogs.ShowMessage("キャッシュをクリアしました。", "VN Update Checker");
            }
        }
    }
}
