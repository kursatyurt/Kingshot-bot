using Bot.Core.Models;
using Bot.Core.Logging;
using Bot.Core.Utils;
using Bot.Core.ImageDetection;
using Bot.Core.LDPlayer;
using Bot.Core.Services;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Drawing;

namespace Bot.Core.Tasks.Modules
{
    /// <summary>Repairs the Guard Station (the city defense): one free repair restores 240 of its 5,000, then a 30 minute cooldown.</summary>
    public class GuardStationTask : BaseTaskWithCommonPatterns
    {
        public override TaskType TaskType => TaskType.GuardStation;
        public override string Name => "Guard Station";
        protected override string GetImageFolderName() => "guardstation";

        // ponytail: fixed wait after a repair instead of reading the cooldown timer; the button is grey meanwhile, so an early tap does nothing
        protected override TimeSpan MinInterval => TimeSpan.FromMinutes(31);

        private new readonly UnifiedTemplateMatchingService _templateMatcher = new UnifiedTemplateMatchingService(new LogService());
        private readonly string _templateFolder = Path.Combine(AppContext.BaseDirectory, "templates", "images", "guardstation");

        protected override async Task<TaskExecutionDetails> ExecuteTaskLogicAsync(
            AccountSettings account,
            LogService logger,
            CancellationToken cancellationToken,
            bool isReRun = false,
            IUserNotificationService? userNotifications = null)
        {
            try
            {
                var repair = Path.Combine(_templateFolder, "repair.png");
                if (!File.Exists(repair)) return FailConfiguration("Step 1: Setup", $"Template not found: {repair}");

                var locator = new LocatorService(logger, account);
                if (!await locator.EnsureViewAsync(ViewType.BaseView, account.InstanceNumber, cancellationToken))
                    return FailNavigation("Step 2: Navigating to the city", "Could not reach the city");
                var adb = await ADBMigrationHelper.GetConnectionAsync(account.InstanceNumber, logger, cancellationToken);
                if (adb == null) return FailConnection("Step 3: Connecting to emulator", "Failed to establish ADB connection");

                // The wall-icon bubble floats over the Guard Station only while it is damaged; the top bar can hide it, so drag the city down once
                var area = new Rectangle(0, 100, 720, 1000);
                (bool found, Rectangle rect, double conf) bubble = default;
                for (var look = 0; look < 2 && !bubble.found; look++)
                {
                    if (look == 1)
                    {
                        await ADBMigrationHelper.SwipeAsync(adb, 400, 500, 400, 800, 800, logger, cancellationToken);
                        await Bot.Core.Utils.Pace.Delay(3000, cancellationToken); // the city keeps sliding: tap only once it stopped
                    }
                    var shot = await ADBMigrationHelper.TakeScreenshotAsync(adb, logger, cancellationToken);
                    // ponytail: 0.62 because the city darkens at night (icon scores 0.68 then, 0.99 by day; anything else stays under 0.55)
                    bubble = _templateMatcher.MatchTemplate(shot, repair, account.InstanceNumber, 0.62, searchArea: area);
                }
                if (!bubble.found) return TaskExecutionDetails.Succeeded("Guard Station needs no repair");

                var c = bubble.rect.GetCenter();
                logger.LogInfo($"[GuardStation] Repair icon at ({c.X}, {c.Y}) with confidence {bubble.conf:F3}");
                await ADBMigrationHelper.TapAsync(adb, c.X, c.Y, logger, cancellationToken);

                string? title = null;
                using var ocr = new OCRService(logger);
                for (var look = 0; look < 5 && title?.Contains("Guard", StringComparison.OrdinalIgnoreCase) != true; look++)
                {
                    await Bot.Core.Utils.Pace.Delay(1500, cancellationToken);
                    var page = await ADBMigrationHelper.TakeScreenshotAsync(adb, logger, cancellationToken);
                    title = ocr.ExtractBrightTextFromScreenArea(page, new Rectangle(90, 15, 300, 50));
                }
                if (title?.Contains("Guard", StringComparison.OrdinalIgnoreCase) != true)
                {
                    logger.LogWarning($"[GuardStation] Guard Station screen did not open (title '{title}')");
                    await locator.EnsureViewAsync(ViewType.BaseView, account.InstanceNumber, cancellationToken);
                    return TaskExecutionDetails.Failed("Guard Station screen did not open");
                }

                await ADBMigrationHelper.TapAsync(adb, 360, 1213, logger, cancellationToken); // Repair Guard Station (free)
                await Bot.Core.Utils.Pace.Delay(1500, cancellationToken);
                await ADBMigrationHelper.TapAsync(adb, 50, 40, logger, cancellationToken); // back arrow
                await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                await locator.EnsureViewAsync(ViewType.BaseView, account.InstanceNumber, cancellationToken);

                logger.LogInfo("[GuardStation] Repaired the Guard Station");
                return TaskExecutionDetails.Succeeded("Guard Station repaired");
            }
            catch (OperationCanceledException)
            {
                return TaskExecutionDetails.Failed("Task was cancelled");
            }
            catch (Exception ex)
            {
                logger.LogError($"[GuardStation] Error: {ex.Message}");
                return TaskExecutionDetails.FailedWith(FailureCategory.Unknown, "Unexpected error", ex.Message, recoveryNeeded: true);
            }
        }
    }
}
