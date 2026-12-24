using Bot.Core.Models;
using Bot.Core.Logging;
using Bot.Core.Utils;
using Bot.Core.Exceptions;
using Bot.Core.Services;
using System.Threading.Tasks;
using System.Threading;
using System;
using System.IO;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Text.RegularExpressions;
using System.Drawing;
using Bot.Core.ImageDetection;
using Bot.Core.Config;
using Bot.Core.LDPlayer;
using System.Text.Json;

namespace Bot.Core.Tasks.Modules
{
    /// <summary>
    /// Exception thrown when no troops are available for farming.
    /// </summary>
    public class NoTroopsAvailableException : Exception
    {
        public NoTroopsAvailableException() : base("No troops available for farming") { }
    }

    /// <summary>
    /// Handles automated resource gathering in the game by sending marches to resource tiles.
    /// </summary>
    public class FarmingTask : BaseTaskWithCommonPatterns
    {
        public override TaskType TaskType => TaskType.Farming;
        public override string Name => "Farming";

        // Static instance-specific farming rotation indexes to maintain state across runs
        private static readonly ConcurrentDictionary<int, int> _farmingRotationIndexes = new();
        private static readonly ConcurrentDictionary<int, (ResourceType Type, DateTime Until)> _priorityResource = new();

        /// <summary>
        /// The Town Center upgrade is short of this resource (backpack exhausted): farm it first until the upgrade
        /// can start. Cleared by Auto Build once the requirements are met; expires after 3 hours otherwise.
        /// </summary>
        public static bool TownCenterIsShortOfResources(int instance) =>
            _priorityResource.TryGetValue(instance, out var p) && DateTime.UtcNow < p.Until;

        public static void SetPriorityResource(int instance, ResourceType? type)
        {
            if (type is ResourceType t) _priorityResource[instance] = (t, DateTime.UtcNow.AddHours(3));
            else _priorityResource.TryRemove(instance, out _);
        }
        // Survives bot restarts, which otherwise always started over with the first resource (Bread got 3x the marches)
        private static readonly string RotationFile = Path.Combine(AppContext.BaseDirectory, "data", "farming_rotation.json");

        private static int LoadRotationIndex(int instance)
        {
            try
            {
                var saved = System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, int>>(File.ReadAllText(RotationFile));
                return saved != null && saved.TryGetValue(instance, out var index) ? index : 0;
            }
            catch { return 0; }
        }

        private static void SaveRotationIndexes()
        {
            try
            {
                // Accounts that haven't farmed since the bot started aren't loaded yet: keep their saved place, or the
                // first account to send after a restart reset the others to Bread
                if (File.Exists(RotationFile) && System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, int>>(File.ReadAllText(RotationFile)) is { } saved)
                    foreach (var (instance, index) in saved) _farmingRotationIndexes.TryAdd(instance, index);
                Directory.CreateDirectory(Path.GetDirectoryName(RotationFile)!);
                File.WriteAllText(RotationFile, System.Text.Json.JsonSerializer.Serialize(_farmingRotationIndexes.ToDictionary(kv => kv.Key, kv => kv.Value)));
            }
            catch { /* rotation is best effort */ }
        }

        /// <summary>
        /// When the first march of each instance is back home (UTC), read from the march panel. The cycle manager
        /// wakes up shortly after the earliest one instead of a fixed wait, so returned marches are not left idle.
        /// </summary>
        public static readonly ConcurrentDictionary<int, DateTime> NextMarchReturn = new();
        // Every slot busy: nothing to send until the first march is home (the timer is capped at 15 min)
        // The Wilderness tab lists every march: an Idle one goes at once, otherwise wait for the first timer to end
        protected override bool OnCooldown(AccountSettings account)
        {
            _intelSlot.TryAdd(account.InstanceNumber, IntelSlot());
            if (IntelRefreshed(account.InstanceNumber)) return false; // the gatherers are recalled even with every march out
            if (AutoHuntTask.MarchesHeld(account.InstanceNumber)) return true;
            if (_rallyPhase.TryGetValue(account.InstanceNumber, out var rallies) && DateTime.UtcNow < rallies) return false;
            if (SidePanelStatus.Latest(account.InstanceNumber) is { } p && p.Wilderness.Any(r => r.Timer != null || r.Idle))
                return !p.Wilderness.Any(r => r.Idle) && !p.Dots.Any(d => d.StartsWith("Wilderness:"))
                    && DateTime.UtcNow < p.At + p.Wilderness.Where(r => r.Timer != null).Min(r => r.Timer!.Value);
            return NextMarchReturn.TryGetValue(account.InstanceNumber, out var back) && DateTime.UtcNow < back;
        }
        private readonly string _templateFolder;

        // Constants for polling and timeouts
        private const int POLL_INTERVAL_MS = 200;  // Check every 200ms
        private const int MAX_WAIT_TIME_MS = 5000; // 5 seconds total wait time
        // After Search the camera pans to the tile before its card opens: a mine 11 km away takes ~3.5 s, so
        // Iron and Wood (usually the farthest) timed out at every level
        private const int GATHER_WAIT_TIME_MS = 12000;
        private const double TEMPLATE_MATCH_THRESHOLD = 0.6; // Consistent threshold for template matching

        public FarmingTask()
        {
            // Get the application's base directory and combine with template path
            string baseDir = AppContext.BaseDirectory;
            _templateFolder = Path.Combine(baseDir, "templates", "images", "farming");

            // Ensure template directory exists
            if (!Directory.Exists(_templateFolder))
            {
                Directory.CreateDirectory(_templateFolder);
            }
        }

        // UI element coordinates
        private static readonly Rectangle FirstMarchStatusRect = new Rectangle(55, 248, 110, 24); // "Returning" / "Gathering" above that timer
        private static readonly Rectangle FirstMarchTimerRect = new Rectangle(90, 268, 90, 26);  // "00:01:31" under the first march in the map's march panel
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, DateTime> _nextTerrorRally = new();

        /// <summary>
        /// World map search → Terror (lowest level) → Search → Rally (25 stamina) → 3 min → Hold a rally → Deploy.
        /// Without stamina or a free march the game shows another dialog instead of "Hold a rally": back out.
        /// </summary>
        private async Task<bool> HoldTerrorRallyAsync(AccountSettings account, LogService logger, CancellationToken cancellationToken)
        {
            if (_nextTerrorRally.TryGetValue(account.InstanceNumber, out var next) && DateTime.UtcNow < next) return false;
            _nextTerrorRally[account.InstanceNumber] = DateTime.UtcNow.AddMinutes(20);

            await ClickRandomInRectAsync(account.InstanceNumber, logger, SearchIconRect);
            await Bot.Core.Utils.Pace.Delay(2000, cancellationToken);
            await ScrollSearchRowToStartAsync(account, logger, cancellationToken);
            await ClickAsync(account.InstanceNumber, logger, new Point(245, 900)); // Terror tab
            await Bot.Core.Utils.Pace.Delay(1200, cancellationToken);
            await ClickAsync(account.InstanceNumber, logger, new Point(360, 1215)); // Search
            await Bot.Core.Utils.Pace.Delay(3000, cancellationToken);
            await ClickAsync(account.InstanceNumber, logger, new Point(360, 490)); // Rally on the Terror's card
            await Bot.Core.Utils.Pace.Delay(2500, cancellationToken);
            var hold = await TakeScreenshotAsync(account.InstanceNumber, logger);
            if (hold == null || !IsCyanArea(hold, new Rectangle(240, 822, 240, 50)))
            {
                logger.LogInfo($"[{account.AccountName}] No Terror rally now (no stamina or free march)");
                // Back closes the rally dialog; the search panel under it needs a second Back
                var mapView = Path.Combine(AppContext.BaseDirectory, "templates", "images", "locator", "map-view.png");
                for (int back = 0; back < 2; back++)
                {
                    await PressBackAsync(account.InstanceNumber, logger);
                    await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                    if (await TakeScreenshotAsync(account.InstanceNumber, logger) is { } map && _templateMatcher.MatchTemplate(map, mapView, account.InstanceNumber, 0.7).found) break;
                }
                await new LocatorService(logger, account).EnsureViewAsync(ViewType.MapView, account.InstanceNumber, cancellationToken);
                return false;
            }
            await ClickAsync(account.InstanceNumber, logger, new Point(130, 587)); // always 3 min (user's choice)
            await Bot.Core.Utils.Pace.Delay(800, cancellationToken);
            await ClickAsync(account.InstanceNumber, logger, new Point(360, 847)); // Hold a rally
            await Bot.Core.Utils.Pace.Delay(2500, cancellationToken);
            var deploy = await TakeScreenshotAsync(account.InstanceNumber, logger);
            if (deploy == null || !IsCyanArea(deploy, new Rectangle(420, 1180, 250, 20)))
            {
                logger.LogInfo($"[{account.AccountName}] Terror rally not started: no Deploy screen after Hold a rally (a pop-up instead, usually low stamina)");
                await new LocatorService(logger, account).EnsureViewAsync(ViewType.MapView, account.InstanceNumber, cancellationToken);
                return false;
            }
            await ClickAsync(account.InstanceNumber, logger, new Point(548, 1210)); // Deploy (troops come pre-filled)
            await Bot.Core.Utils.Pace.Delay(2500, cancellationToken);
            await ConfirmFormationWarningAsync(account, logger, cancellationToken);
            var after = await TakeScreenshotAsync(account.InstanceNumber, logger);
            if (after != null && new OCRService(logger).ExtractTextFromScreenArea(after, new Rectangle(220, 115, 280, 60))?.ToLower().Contains("more") == true)
            {
                // Under 25 stamina the game offers "Get More" (stamina items, gems) over the Deploy screen: never use
                // it. Close both and try again once stamina has refilled (about 1 per 6 minutes).
                logger.LogInfo($"[{account.AccountName}] No stamina for a Terror rally; saving stamina (no beast hunts) for 2.5 hours");
                await ClickAsync(account.InstanceNumber, logger, new Point(668, 145));
                await Bot.Core.Utils.Pace.Delay(800, cancellationToken);
                await PressBackAsync(account.InstanceNumber, logger);
                await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                // Beasts take 10 stamina each, so it would never reach 25: hold them until the rally's next try
                _nextTerrorRally[account.InstanceNumber] = _nextBeastHunt[account.InstanceNumber] = DateTime.UtcNow.AddMinutes(150);
                await new LocatorService(logger, account).EnsureViewAsync(ViewType.MapView, account.InstanceNumber, cancellationToken);
                return false;
            }
            logger.LogInfo($"[{account.AccountName}] ⚔️ Holding a Terror rally");
            _nextTerrorRally[account.InstanceNumber] = DateTime.UtcNow.AddMinutes(10);
            return true;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, DateTime> _nextBeastHunt = new();

        /// <summary>
        /// The search panel's row (Beasts, Terror, Great Mill, Bread, ...) keeps its last scroll: after a resource search
        /// Beasts and Terror are off-screen and their spots hold Great Mill and Bread, so no rally or beast hunt ever started.
        /// </summary>
        private async Task ScrollSearchRowToStartAsync(AccountSettings account, LogService logger, CancellationToken cancellationToken)
        {
            for (int swipe = 0; swipe < 2; swipe++)
            {
                await SwipeAsync(account.InstanceNumber, logger, new Point(150, 900), new Point(650, 900), 400);
                await Bot.Core.Utils.Pace.Delay(800, cancellationToken);
            }
        }

        // Intel missions refresh at 00:00, 08:00 and 16:00 UTC (2 minutes of slack for the game to list them)
        private static readonly ConcurrentDictionary<int, long> _intelSlot = new();
        private static long IntelSlot() => (DateTime.UtcNow.Ticks - TimeSpan.FromMinutes(2).Ticks) / TimeSpan.FromHours(8).Ticks;
        // After a refresh's Intel missions, stamina goes to Terror rallies before any march gathers (2 h at most)
        private static readonly ConcurrentDictionary<int, DateTime> _rallyPhase = new();
        private static bool IntelRefreshed(int instance) => _intelSlot.TryGetValue(instance, out var slot) && slot != IntelSlot();

        /// <summary>
        /// World map march panel: every row has a Recall arrow at x=218 (rows 61 px apart, first at y=270) → "Recall squad?"
        /// → Confirm. Only rows reading "Gathering" are tapped, and Confirm only under that question.
        /// </summary>
        private async Task RecallGatherersAsync(AccountSettings account, LogService logger, CancellationToken cancellationToken)
        {
            using var statusOcr = new OCRService(logger, new OCRConfiguration { CharacterWhitelist = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz", PageSegMode = Tesseract.PageSegMode.SingleLine });
            int recalled = 0;
            for (int pass = 0; pass < 6; pass++) // 4 marches; a recalled row may move, so the panel is read again each time
            {
                var panel = await TakeScreenshotAsync(account.InstanceNumber, logger);
                if (panel == null) break;
                int row = Enumerable.Range(0, 4).Where(r => statusOcr.ExtractBrightTextFromScreenArea(panel, new Rectangle(55, 248 + 61 * r, 110, 24), 190)
                    .Contains("Gather", StringComparison.OrdinalIgnoreCase)).DefaultIfEmpty(-1).First();
                if (row < 0) break;
                await ClickAsync(account.InstanceNumber, logger, new Point(218, 270 + 61 * row));
                await Bot.Core.Utils.Pace.Delay(1500, cancellationToken);
                var dialog = await TakeScreenshotAsync(account.InstanceNumber, logger);
                if (dialog != null && IsCyanArea(dialog, new Rectangle(400, 765, 220, 40))
                    && new OCRService(logger).ExtractTextFromScreenArea(dialog, new Rectangle(150, 575, 420, 60))?.Contains("ecall", StringComparison.OrdinalIgnoreCase) == true)
                {
                    await ClickAsync(account.InstanceNumber, logger, new Point(512, 788)); // Confirm
                    recalled++;
                }
                else
                    await PressBackAsync(account.InstanceNumber, logger);
                await Bot.Core.Utils.Pace.Delay(1500, cancellationToken);
            }
            logger.LogInfo($"[{account.AccountName}] 🔙 Recalled {recalled} gathering march(es) for the Intel missions");
        }

        /// <summary>"154.4 M", "421.5 K": the game always shows one decimal next to a suffix, and OCR often drops the point ("103M" is 10.3 M).</summary>
        public static double? ParseAmount(string? text)
        {
            var m = Regex.Match(text ?? "", @"^\s*([\d.,]+)\s*([KMB]?)\s*$", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            var digits = m.Groups[1].Value.Replace(',', '.');
            var suffix = m.Groups[2].Value.ToUpperInvariant();
            if (suffix != "" && !digits.Contains('.') && digits.Length > 1) digits = digits[..^1] + "." + digits[^1];
            if (!double.TryParse(digits, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)) return null;
            return v * (suffix switch { "K" => 1e3, "M" => 1e6, "B" => 1e9, _ => 1.0 });
        }

        /// <summary>
        /// OCR reads only black-on-white: keep the pixels of one colour range (HSV) in the area, white-pad it and read it. Thin digits
        /// ("11.5") read right only when enlarged first, short strings ("7.1 M") only at 1x, so try both and keep the first that is an amount.
        /// </summary>
        private static string ReadMasked(byte[] shot, OpenCvSharp.Rect area, OpenCvSharp.Scalar lo, OpenCvSharp.Scalar hi, OCRService ocr)
        {
            using var img = OpenCvSharp.Cv2.ImDecode(shot, OpenCvSharp.ImreadModes.Color);
            using var crop = new OpenCvSharp.Mat(img, area);
            string text = "";
            foreach (var scale in new[] { 3.0, 1.0 })
            {
                using var roi = new OpenCvSharp.Mat();
                OpenCvSharp.Cv2.Resize(crop, roi, new OpenCvSharp.Size(), scale, scale, OpenCvSharp.InterpolationFlags.Cubic);
                using var hsv = new OpenCvSharp.Mat();
                OpenCvSharp.Cv2.CvtColor(roi, hsv, OpenCvSharp.ColorConversionCodes.BGR2HSV);
                using var mask = new OpenCvSharp.Mat();
                OpenCvSharp.Cv2.InRange(hsv, lo, hi, mask);
                using var inverted = new OpenCvSharp.Mat();
                OpenCvSharp.Cv2.BitwiseNot(mask, inverted);
                using var padded = new OpenCvSharp.Mat();
                OpenCvSharp.Cv2.CopyMakeBorder(inverted, padded, 10, 10, 10, 10, OpenCvSharp.BorderTypes.Constant, OpenCvSharp.Scalar.White);
                text = ocr.ExtractTextFromScreenArea(padded.ToBytes(".png"), new Rectangle(0, 0, padded.Width, padded.Height)) ?? "";
                if (ParseAmount(text) != null) break;
            }
            return text;
        }

        /// <summary>
        /// What the account owns of each resource beyond the Storehouse's protection: tap the bread chip in the top bar, read the
        /// Overview's "Owns" figure (dark) and the secured one (orange) under it, close it. Null when it did not open or a number could not be read.
        /// </summary>
        private async Task<Dictionary<ResourceType, double>?> ReadStocksAsync(AccountSettings account, LogService logger, CancellationToken cancellationToken)
        {
            await ClickAsync(account.InstanceNumber, logger, new Point(500, 28));
            Dictionary<ResourceType, double>? stocks = null;
            var ocr = new OCRService(logger);
            string seen = "";
            for (int i = 0; i < 4 && stocks == null; i++) // the panel slides in; the title is white on tan and OCR cannot read it, so the four amounts are the check
            {
                await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                var shot = await TakeScreenshotAsync(account.InstanceNumber, logger);
                if (shot == null) continue;
                var found = new Dictionary<ResourceType, double>();
                seen = "";
                foreach (var (type, y) in new[] { (ResourceType.Bread, 480), (ResourceType.Wood, 596), (ResourceType.Stone, 712), (ResourceType.Iron, 828) })
                {
                    var o = ReadMasked(shot, new OpenCvSharp.Rect(440, y, 160, 44), new OpenCvSharp.Scalar(0, 0, 0), new OpenCvSharp.Scalar(180, 255, 130), ocr);
                    var s = ReadMasked(shot, new OpenCvSharp.Rect(440, y + 44, 160, 40), new OpenCvSharp.Scalar(5, 110, 140), new OpenCvSharp.Scalar(28, 255, 255), ocr);
                    seen += $" {type}:'{o.Trim()}'/'{s.Trim()}'";
                    if (ParseAmount(o) is double owned && ParseAmount(s) is double secured && secured <= owned * 1.001)
                        found[type] = Math.Max(0, owned - secured);
                }
                if (found.Count == 4) stocks = found;
            }
            if (stocks == null) logger.LogInfo($"[{account.AccountName}] Resource overview not read (owned/secured OCR:{seen})");
            await PressBackAsync(account.InstanceNumber, logger);
            await Bot.Core.Utils.Pace.Delay(800, cancellationToken);
            await new LocatorService(logger, account).EnsureViewAsync(ViewType.MapView, account.InstanceNumber, cancellationToken);
            return stocks;
        }

        /// <summary>Marches gathering each resource now, from the side panel's Wilderness rows ("Gathering Lv.8 Idle Quarry").</summary>
        // ponytail: the scan is from the start of the cycle, so a march home since then still counts
        private static Dictionary<ResourceType, int> ResourcesBeingGathered(int instance)
        {
            var count = new Dictionary<ResourceType, int>();
            foreach (var row in SidePanelStatus.Latest(instance)?.Wilderness.Where(r => r.Timer != null && r.Is("Gathering")) ?? Enumerable.Empty<PanelRow>())
            {
                ResourceType? type = row.Is("Mill") ? ResourceType.Bread : row.Is("Lumber") ? ResourceType.Wood : row.Is("Quarry") ? ResourceType.Stone : row.Is("Iron") ? ResourceType.Iron : null;
                if (type is ResourceType t) count[t] = count.GetValueOrDefault(t) + 1;
            }
            return count;
        }

        /// <summary>
        /// World map search → Beasts → Search → Attack (10 stamina) → Deploy. A search above the account's
        /// "Max opponent" level finds nothing, so the level is lowered and the search repeated. Without stamina or
        /// a free march another dialog shows instead of the deploy page: back out.
        /// </summary>
        private async Task<bool> HuntBeastAsync(AccountSettings account, LogService logger, CancellationToken cancellationToken)
        {
            if (_nextBeastHunt.TryGetValue(account.InstanceNumber, out var next) && DateTime.UtcNow < next) return false;
            _nextBeastHunt[account.InstanceNumber] = DateTime.UtcNow.AddMinutes(10);
            var locator = new LocatorService(logger, account);

            await ClickRandomInRectAsync(account.InstanceNumber, logger, SearchIconRect);
            await Bot.Core.Utils.Pace.Delay(2000, cancellationToken);
            await ScrollSearchRowToStartAsync(account, logger, cancellationToken);
            await ClickAsync(account.InstanceNumber, logger, new Point(88, 900)); // Beasts tab
            await Bot.Core.Utils.Pace.Delay(1200, cancellationToken);
            Point? attack = null;
            for (int tries = 0; tries < 3 && attack == null; tries++)
            {
                if (tries > 0) { await ClickAsync(account.InstanceNumber, logger, new Point(70, 1053)); await Bot.Core.Utils.Pace.Delay(600, cancellationToken); } // level −1
                await ClickAsync(account.InstanceNumber, logger, new Point(360, 1215)); // Search
                await Bot.Core.Utils.Pace.Delay(3000, cancellationToken);
                var card = await TakeScreenshotAsync(account.InstanceNumber, logger);
                attack = card == null ? null : FindOrangeButton(card);
            }
            if (attack is not Point a)
            {
                logger.LogInfo($"[{account.AccountName}] No beast found to hunt");
                await PressBackAsync(account.InstanceNumber, logger); // close the search panel
                await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                var panel = await TakeScreenshotAsync(account.InstanceNumber, logger);
                if (panel != null && IsCyanArea(panel, new Rectangle(400, 1180, 120, 12))) // the first back only closed the beast card
                {
                    await PressBackAsync(account.InstanceNumber, logger);
                    await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                }
                await locator.EnsureViewAsync(ViewType.MapView, account.InstanceNumber, cancellationToken);
                return false;
            }
            await ClickAsync(account.InstanceNumber, logger, a); // Attack
            await Bot.Core.Utils.Pace.Delay(2500, cancellationToken);
            var deploy = await TakeScreenshotAsync(account.InstanceNumber, logger);
            if (deploy == null || !IsCyanArea(deploy, new Rectangle(420, 1180, 250, 20)))
            {
                logger.LogInfo($"[{account.AccountName}] No beast hunt now (no stamina or free march)");
                await PressBackAsync(account.InstanceNumber, logger);
                await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                var still = await TakeScreenshotAsync(account.InstanceNumber, logger);
                if (still != null && IsCyanArea(still, new Rectangle(400, 1180, 120, 12))) // the search panel's Search button
                {
                    await PressBackAsync(account.InstanceNumber, logger);
                    await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                }
                await locator.EnsureViewAsync(ViewType.MapView, account.InstanceNumber, cancellationToken);
                return false;
            }
            await ClickAsync(account.InstanceNumber, logger, new Point(548, 1210)); // Deploy (troops come pre-filled)
            await Bot.Core.Utils.Pace.Delay(2500, cancellationToken);
            await ConfirmFormationWarningAsync(account, logger, cancellationToken);
            var after = await TakeScreenshotAsync(account.InstanceNumber, logger);
            if (after != null && new OCRService(logger).ExtractTextFromScreenArea(after, new Rectangle(220, 115, 280, 60))?.ToLower().Contains("more") == true)
            {
                // Not enough stamina: the game offers "Get More" over the Deploy screen. Close both and wait for stamina.
                logger.LogInfo($"[{account.AccountName}] No stamina for a beast hunt, retrying in 30 minutes");
                await ClickAsync(account.InstanceNumber, logger, new Point(668, 145));
                await Bot.Core.Utils.Pace.Delay(800, cancellationToken);
                await PressBackAsync(account.InstanceNumber, logger);
                await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                _nextBeastHunt[account.InstanceNumber] = DateTime.UtcNow.AddMinutes(30);
                await locator.EnsureViewAsync(ViewType.MapView, account.InstanceNumber, cancellationToken);
                return false;
            }
            logger.LogInfo($"[{account.AccountName}] 🐺 Hunting a beast");
            _nextBeastHunt[account.InstanceNumber] = DateTime.UtcNow.AddMinutes(3); // the march is back in about 90 s
            return true;
        }

        /// <summary>The orange Attack button on a beast's card (its height on screen varies).</summary>
        private static Point? FindOrangeButton(byte[] screenshot)
        {
            using var img = OpenCvSharp.Cv2.ImDecode(screenshot, OpenCvSharp.ImreadModes.Color);
            if (img.Empty()) return null;
            using var hsv = new OpenCvSharp.Mat();
            OpenCvSharp.Cv2.CvtColor(img, hsv, OpenCvSharp.ColorConversionCodes.BGR2HSV);
            using var mask = new OpenCvSharp.Mat();
            OpenCvSharp.Cv2.InRange(hsv, new OpenCvSharp.Scalar(5, 150, 180), new OpenCvSharp.Scalar(22, 255, 255), mask);
            OpenCvSharp.Cv2.FindContours(mask, out var contours, out _, OpenCvSharp.RetrievalModes.External, OpenCvSharp.ContourApproximationModes.ApproxSimple);
            var r = contours.Select(OpenCvSharp.Cv2.BoundingRect)
                .FirstOrDefault(b => b.Width > 180 && b.Width < 280 && b.Height > 45 && b.Height < 90 && b.Y > 300 && b.Y < 800);
            return r.Width == 0 ? null : new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
        }

        /// <summary>
        /// A formation short of a troop type gets "Confirmation: ... not enough Infantry! Proceed anyway?" after Deploy:
        /// tick "Don't show this again today" and Deploy, or the march never leaves.
        /// </summary>
        private async Task ConfirmFormationWarningAsync(AccountSettings account, LogService logger, CancellationToken cancellationToken)
        {
            var shot = await TakeScreenshotAsync(account.InstanceNumber, logger);
            if (shot == null || new OCRService(logger).ExtractTextFromScreenArea(shot, new Rectangle(220, 425, 280, 45))?.Contains("Confirm", StringComparison.OrdinalIgnoreCase) != true) return;
            logger.LogInfo($"[{account.AccountName}] Formation warning: deploying anyway");
            await ClickAsync(account.InstanceNumber, logger, new Point(212, 714)); // Don't show this again today
            await Bot.Core.Utils.Pace.Delay(400, cancellationToken);
            await ClickAsync(account.InstanceNumber, logger, new Point(510, 789)); // Deploy
            await Bot.Core.Utils.Pace.Delay(1500, cancellationToken);
        }

        private static readonly ConcurrentDictionary<int, int> _freeMarches = new();
        private const int SliderLeft = 243, SliderWidth = 352, SliderFullX = 530; // a row's slider track on the Deploy page

        /// <summary>
        /// The Deploy page pre-fills every troop, so the first march took them all and the other marches had none.
        /// With n free marches each troop row is set to 1/n of what is at home (tapping the track jumps there), so the
        /// marches share the troops. Rows whose track is still green to its right end are untouched; a row set to 1/n
        /// is grey there, so it is not set twice while the list scrolls.
        /// </summary>
        private async Task SplitTroopsAsync(AccountSettings account, LogService logger, CancellationToken ct)
        {
            if (!_freeMarches.TryGetValue(account.InstanceNumber, out var n) || n < 2) return;
            int x = SliderLeft + SliderWidth / n, inst = account.InstanceNumber, tapped = 0;
            logger.LogInfo($"[{account.AccountName}] Splitting troops: {n} free marches, each row to 1/{n}");
            for (int up = 0; up < 3; up++) await SwipeAsync(inst, logger, new Point(360, 700), new Point(360, 1000), 300); // list to the top
            await Bot.Core.Utils.Pace.Delay(1200, ct);
            int still = 0;
            for (int page = 0; page < 14 && !ct.IsCancellationRequested; page++)
            {
                var shot = await TakeScreenshotAsync(inst, logger);
                if (shot == null) break;
                var rows = FullSliderRows(shot);
                logger.LogInfo($"[{account.AccountName}] Split page {page}: {rows.Count} untouched rows at y={string.Join(",", rows)}");
                foreach (var y in rows)
                {
                    await ClickAsync(inst, logger, new Point(x, y));
                    await Bot.Core.Utils.Pace.Delay(300, ct);
                    tapped++;
                }
                var before = await TakeScreenshotAsync(inst, logger);
                await SwipeAsync(inst, logger, new Point(360, 1000), new Point(360, 700), 500);
                await Bot.Core.Utils.Pace.Delay(1200, ct);
                var after = await TakeScreenshotAsync(inst, logger);
                // the list is at its end when a swipe leaves the screen unchanged (twice, in case a frame was still moving)
                still = before != null && after != null && before.AsSpan().SequenceEqual(after) ? still + 1 : 0;
                if (still >= 2) break;
            }
            logger.LogInfo($"[{account.AccountName}] Split troops: {tapped} rows set to 1/{n}");
        }

        // y of every fully visible troop row whose slider is still full (green at x=530, past the 50% mark a split can reach)
        private static List<int> FullSliderRows(byte[] screenshot)
        {
            var rows = new List<int>();
            using var img = OpenCvSharp.Cv2.ImDecode(screenshot, OpenCvSharp.ImreadModes.Color);
            if (img.Empty()) return rows;
            int start = -1;
            for (int y = 645; y <= 1045; y++)
            {
                var px = img.At<OpenCvSharp.Vec3b>(y, SliderFullX); // BGR
                bool green = px.Item1 > 190 && px.Item2 < 60 && px.Item0 > 100 && px.Item0 < 180; // track green (13,218,138 RGB); grey once set
                if (green && start < 0) start = y;
                if ((!green || y == 1045) && start >= 0)
                {
                    if (y - start >= 18 && y - start <= 40 && start > 650 && y < 1042) rows.Add((start + y) / 2);
                    start = -1;
                }
            }
            return rows;
        }

        private static bool IsCyanArea(byte[] screenshot, Rectangle rect)
        {
            using var img = OpenCvSharp.Cv2.ImDecode(screenshot, OpenCvSharp.ImreadModes.Color);
            if (img.Empty()) return false;
            using var roi = new OpenCvSharp.Mat(img, new OpenCvSharp.Rect(rect.X, rect.Y, rect.Width, rect.Height));
            var m = OpenCvSharp.Cv2.Mean(roi); // BGR
            return m.Val0 > 170 && m.Val1 > 160 && m.Val2 < 120;
        }

        private static readonly Rectangle SearchIconRect = new Rectangle(20, 855, 47, 43);  // Search icon in top menu
        private static readonly Rectangle ResourceScrollArea = new Rectangle(0, 820, 718, 180);  // Resource selection area (icons start at y≈842)
        // The bar ignores fast swipes from the screen edge and swipes above y≈920; a slow 600→120 drag at y=925 scrolls it
        private const int ResourceSwipeY = 925;
        private static readonly Rectangle GatherButtonArea = new Rectangle(257, 592, 207, 72);  // 257,592 to 464,664
        private static readonly Rectangle SearchButtonArea = new Rectangle(117, 1166, 414, 102);  // 117,1166 to 531,1268
        private static readonly Rectangle DeployButtonArea = new Rectangle(388, 1159, 315, 107);  // From AutoHuntTask: 388,1159 to 703,1266
        private static readonly Rectangle MaxMarchArea = new Rectangle(234, 311, 244, 57);  // 234,311 to 478,368
        private static readonly Rectangle LevelTextRect = new Rectangle(102, 991, 426, 40);  // 102,991 to 528,1031
        private static readonly Rectangle LevelPlusButtonRect = new Rectangle(470, 1037, 35, 34);
        private static readonly Rectangle LevelMinusButtonRect = new Rectangle(52, 1039, 34, 29);
        private static readonly Rectangle FailedGatherFallbackClickRect = new Rectangle(201, 398, 300, 403);
        
        /// <summary>
        /// Main execution method for the farming task.
        /// </summary>
        protected override async Task<TaskExecutionDetails> ExecuteTaskLogicAsync(AccountSettings account, LogService logger, CancellationToken cancellationToken, bool isReRun = false, IUserNotificationService? userNotifications = null)
        {
            try
            {
                logger.LogInfo($"[{account.AccountName}] Starting Farming task...");

                // Get AutoHunt settings to check for cooldown
                var autoHuntSettings = GetAutoHuntSettings(account);
                if (autoHuntSettings.LastMarchSentTime.HasValue)
                {
                    var timeSinceLastHunt = DateTime.UtcNow - autoHuntSettings.LastMarchSentTime.Value;
                    var huntCooldown = TimeSpan.FromMinutes(5); // 5 minute cooldown for AutoHunt
                    if (timeSinceLastHunt < huntCooldown)
                    {
                        var waitTime = huntCooldown - timeSinceLastHunt;
                        logger.LogInfo($"[{account.AccountName}] AutoHunt is on cooldown. Waiting for {waitTime.TotalSeconds:F1} seconds before starting farming.");
                        userNotifications?.ShowStatus($"Waiting for AutoHunt cooldown ({waitTime.TotalSeconds:F0}s)", NotificationType.Info);
                        await Task.Delay(waitTime, cancellationToken);
                    }
                }

                // Enhanced march timer checking using the new MarchTimerService
                var timerService = new MarchTimerService(logger);
                var timerResult = await timerService.CheckActiveMarchTimersAsync(account.InstanceNumber, logger, cancellationToken, userNotifications);
                
                if (timerResult.HasActiveTimers)
                {
                    var statusMessage = timerResult.GetStatusMessage();
                    logger.LogInfo($"[{account.AccountName}] 🕒 {statusMessage}");
                    userNotifications?.ShowStatus($"Farming delayed: {statusMessage}", NotificationType.Warning);
                    
                    // Return special result to indicate we should skip this task and retry later
                    return new TaskExecutionDetails(
                        success: false, 
                        message: "SKIP_AND_RETRY_LATER", 
                        recoveryNeeded: false
                    );
                }
                
                logger.LogInfo($"[{account.AccountName}] ✅ No active march timers detected, proceeding with farming");
                userNotifications?.ShowStatus($"All marches returned - starting farming for {account.AccountName}", NotificationType.Info);

                // OCRService is now instantiated inside the specific methods that use it,
                // allowing for custom configurations for different OCR tasks.

                userNotifications?.ShowStatus("Starting farming task...", NotificationType.Info);
                
                logger.LogInfo($"[{account.AccountName}] 🧭 Ensuring bot is in MapView for farming...");
                var locator = new LocatorService(logger, account);
                // After a game restart or a recovery we can end up in the city, where the march counter is missing too:
                // read as "no march out", the bot then tried to send from the city. Confirm the map before reading it.
                bool onMap = false;
                for (int look = 0; look < 2 && !onMap; look++)
                {
                    await locator.EnsureViewAsync(ViewType.MapView, account.InstanceNumber, cancellationToken);
                    await WaitIfPausedAsync(cancellationToken);
                    await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                    try { onMap = await locator.DetectCurrentViewAsync(account.InstanceNumber, cancellationToken) == ViewType.MapView; }
                    catch (Exception ex) when (ex is not OperationCanceledException) { }
                }
                if (!onMap)
                {
                    logger.LogWarning($"[{account.AccountName}] Could not reach the world map; farming again next cycle");
                    return TaskExecutionDetails.Failed("World map not reached");
                }

                // New Intel missions: every gatherer comes home, the missions go first, then all marches gather again
                if (IntelRefreshed(account.InstanceNumber))
                {
                    logger.LogInfo($"[{account.AccountName}] 🕵️ Intel missions refreshed: recalling the gatherers");
                    await RecallGatherersAsync(account, logger, cancellationToken);
                    AutoHuntTask.HoldMarches(account.InstanceNumber, TimeSpan.FromMinutes(30), keepFor: TimeSpan.FromMinutes(5));
                    _rallyPhase[account.InstanceNumber] = DateTime.UtcNow.AddHours(2);
                    _nextTerrorRally.TryRemove(account.InstanceNumber, out _);
                }
                _intelSlot[account.InstanceNumber] = IntelSlot();
                if (AutoHuntTask.MarchesHeld(account.InstanceNumber))
                    return new TaskExecutionDetails(true, message: "Marches kept home for the Intel missions");

                // Check and activate gathering boost if enabled
                await CheckAndActivateGatheringBoostAsync(account, logger, cancellationToken);

                // Initialize marches count
                int currentMarches = await ReadAvailableMarchesAsync(account, logger, cancellationToken);
                if (currentMarches <= 0)
                {
                    logger.LogInfo($"[{account.AccountName}] No marches available after map view check.");
                    await RecordNextMarchReturnAsync(account, logger); // every slot busy: still learn when the first one is home
                    return new TaskExecutionDetails(true, message: "No marches available.");
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return TaskExecutionDetails.Failed("Farming task cancelled during view location.");
                }

                // A free march and stamina go to a Terror rally first (alliance members auto-join it). The first rally opens the
                // rally phase (an Intel refresh does too): the gatherers come home and all four marches rally, one per free
                // march, until a rally fails with a march free (stamina spent); then every march gathers again.
                var inst = account.InstanceNumber;
                bool wasInPhase = _rallyPhase.TryGetValue(inst, out var rallyUntil) && DateTime.UtcNow < rallyUntil;
                bool inPhase = wasInPhase, rallied = false, failed = false;
                while (currentMarches > 0 && account.FarmingSettings.TerrorRallies)
                {
                    if (inPhase) _nextTerrorRally.TryRemove(inst, out _); // no wait between the rallies of a burst
                    if (!await HoldTerrorRallyAsync(account, logger, cancellationToken)) { failed = true; break; }
                    rallied = inPhase = true;
                    _nextTerrorRally.TryRemove(inst, out _);
                    // With every march home there is no march panel and the first read is only "at least 1": read again
                    currentMarches = await ReadAvailableMarchesAsync(account, logger, cancellationToken, justSentMarch: true);
                }
                if (failed && inPhase)
                {
                    _rallyPhase.TryRemove(inst, out _);
                    logger.LogInfo($"[{account.AccountName}] No more Terror rallies (stamina spent): every march gathers");
                }
                else if (rallied)
                {
                    _rallyPhase[inst] = DateTime.UtcNow.AddHours(2);
                    if (!wasInPhase) await RecallGatherersAsync(account, logger, cancellationToken); // the gatherers rally too
                    return new TaskExecutionDetails(true, message: "Terror rallies: every march rallies until the stamina is spent");
                }
                if (currentMarches <= 0)
                    return new TaskExecutionDetails(true, message: "Terror rally; no march left for gathering");
                // No world-map beast hunts (HuntBeastAsync): at 10 stamina every few minutes they kept the bar under the
                // 25 a rally costs (Nov 13-15: 112 hunts, 24 rallies). Intel-mission beasts are AutoHunt's and still run.

                await WaitIfPausedAsync(cancellationToken);
                if (cancellationToken.IsCancellationRequested) return TaskExecutionDetails.Failed("Task was cancelled");
                await Task.Delay(POLL_INTERVAL_MS, cancellationToken);

                if (account.FarmingTargets == null || !account.FarmingTargets.Any())
                {
                    logger.LogWarning($"[{account.AccountName}] No farming targets configured. Skipping farming task.");
                    return new TaskExecutionDetails(true, message: "No farming targets configured.");
                }

                // Check march limit before starting farming loop
                if (account.FarmingSettings.HasReachedMarchLimit(account.InstanceNumber))
                {
                    var marchesSent = FarmingSettings.GetMarchesSent(account.InstanceNumber);
                    var maxMarches = account.FarmingSettings.MaxFarmingMarches;
                    logger.LogInfo($"[{account.AccountName}] 🛑 March limit reached: {marchesSent}/{maxMarches} marches already sent this session");
                    userNotifications?.ShowStatus($"March limit reached: {marchesSent}/{maxMarches} marches sent", NotificationType.Warning);
                    return new TaskExecutionDetails(true, message: $"March limit reached: {marchesSent}/{maxMarches} marches sent this session");
                }

                // Main farming loop
                int marchesSentSuccessfully = 0;
                int consecutiveFailures = 0; // one failed resource (e.g. no tile nearby) should not end farming for the cycle
                // The targets' "weight" is each resource's share of the unsecured stock (4:4:2:1; what the Storehouse protects
                // does not count): every march goes to the resource furthest below its share
                var stocks = await ReadStocksAsync(account, logger, cancellationToken);
                if (stocks != null)
                    logger.LogInfo($"[{account.AccountName}] 📦 Unsecured stock: " + string.Join(", ", stocks.Select(s => $"{s.Key} {s.Value / 1e6:0.0}M")));
                else
                    logger.LogWarning($"[{account.AccountName}] Could not read the resource stock; rotating the resources instead");
                var sentThisRun = new Dictionary<ResourceType, int>();
                var initialMarchesSent = FarmingSettings.GetMarchesSent(account.InstanceNumber);
                
                try
                {
                    while (true)
                    {
                        if (cancellationToken.IsCancellationRequested) break;
                        
                        // Check for pause at the beginning of each loop iteration
                        await WaitIfPausedAsync(cancellationToken);
                        if (cancellationToken.IsCancellationRequested) break;

                        // Check march limit before sending each march
                        if (account.FarmingSettings.HasReachedMarchLimit(account.InstanceNumber))
                        {
                            var remainingMarches = account.FarmingSettings.GetRemainingMarches(account.InstanceNumber);
                            logger.LogInfo($"[{account.AccountName}] 🛑 March limit reached during farming loop");
                            userNotifications?.ShowStatus($"March limit reached: {account.FarmingSettings.MaxFarmingMarches} marches sent", NotificationType.Warning);
                            break;
                        }
                        
                        currentMarches = await ReadAvailableMarchesAsync(account, logger, cancellationToken, justSentMarch: marchesSentSuccessfully > 0);
                        if (currentMarches <= 0)
                        {
                            logger.LogInfo($"[{account.AccountName}] No more marches available.");
                            break;
                        }

                        // Rotate resources across cycles: start from the one after the last march actually sent. A failed
                        // attempt only moves on within this cycle, so a full queue doesn't skip a resource's turn.
                        int currentIndex = _farmingRotationIndexes.GetOrAdd(account.InstanceNumber, LoadRotationIndex) + consecutiveFailures;
                        FarmingTarget currentTarget = account.FarmingTargets[currentIndex % account.FarmingTargets.Count];
                        if (stocks != null)
                        {
                            // Marches already out (or sent this run) will bring a load each. ponytail: assumes a Lv.8 node's 14 M load
                            // scales with the weight (iron 1/4 of bread), not read from the game; the next stock reading corrects it
                            var out_ = ResourcesBeingGathered(account.InstanceNumber);
                            double Fill(FarmingTarget t) => (stocks[t.ResourceType] + (out_.GetValueOrDefault(t.ResourceType) + sentThisRun.GetValueOrDefault(t.ResourceType)) * 14e6 * Math.Max(1, t.Weight) / 4) / Math.Max(1, t.Weight);
                            currentTarget = account.FarmingTargets.OrderBy(Fill).ElementAt(consecutiveFailures % account.FarmingTargets.Count);
                        }
                        bool priorityMarch = false;
                        if (consecutiveFailures == 0 && _priorityResource.TryGetValue(account.InstanceNumber, out var priority) && DateTime.UtcNow < priority.Until
                            && account.FarmingTargets.FirstOrDefault(t => t.ResourceType == priority.Type) is FarmingTarget wanted)
                        {
                            // The Town Center waits on this resource: gather it first; the rotation resumes afterwards
                            currentTarget = wanted;
                            priorityMarch = true;
                            logger.LogInfo($"[{account.AccountName}] 🎯 Town Center needs {wanted.ResourceType}: gathering it first");
                        }

                        logger.LogInfo($"[{account.AccountName}] 🎯 Attempting to send march for {currentTarget.ResourceType} Level {currentTarget.Level}");

                        // With every march home the map's march counter is missing (read as 1): the side panel's idle March Queue rows give the count
                        var idleQueues = SidePanelStatus.Latest(inst)?.Wilderness.Count(r => r.Is("March Queue") && r.Idle) ?? 0;
                        _freeMarches[inst] = Math.Max(currentMarches, idleQueues - marchesSentSuccessfully);
                        bool marchSent = await ProcessSingleMarchAsync(account, logger, cancellationToken, currentTarget, userNotifications);
                        if (marchSent)
                        {
                            if (!priorityMarch)
                            {
                                _farmingRotationIndexes[account.InstanceNumber] = (currentIndex + 1) % account.FarmingTargets.Count;
                                SaveRotationIndexes();
                            }
                            consecutiveFailures = 0;
                            sentThisRun[currentTarget.ResourceType] = sentThisRun.GetValueOrDefault(currentTarget.ResourceType) + 1;
                            marchesSentSuccessfully++;
                            FarmingSettings.IncrementMarchesSent(account.InstanceNumber);
                            
                            var totalMarchesSent = FarmingSettings.GetMarchesSent(account.InstanceNumber);
                            var marchLimitText = account.FarmingSettings.MaxFarmingMarches > 0 
                                ? $" ({totalMarchesSent}/{account.FarmingSettings.MaxFarmingMarches})" 
                                : "";
                            
                            userNotifications?.ShowSuccess($"Successfully sent troops to {currentTarget.ResourceType} Level {currentTarget.Level}{marchLimitText}");
                            logger.LogInfo($"[{account.AccountName}] 🎯 March sent successfully. Total marches sent this session: {totalMarchesSent}{(account.FarmingSettings.MaxFarmingMarches > 0 ? $"/{account.FarmingSettings.MaxFarmingMarches}" : "")}");
                            await Task.Delay(POLL_INTERVAL_MS, cancellationToken);
                        }
                        else
                        {
                            if (++consecutiveFailures >= account.FarmingTargets.Count)
                            {
                                logger.LogWarning($"[{account.AccountName}] Failed to send march for {currentTarget.ResourceType}; every resource failed in a row. Stopping farming for this cycle.");
                                break;
                            }
                            logger.LogWarning($"[{account.AccountName}] Failed to send march for {currentTarget.ResourceType}; trying the next resource.");
                            await PressBackAsync(account.InstanceNumber, logger); // close the resource search panel left open
                            await Bot.Core.Utils.Pace.Delay(800, cancellationToken);
                            await locator.EnsureViewAsync(ViewType.MapView, account.InstanceNumber); // start the next search from the map
                        }
                        await Task.Delay(POLL_INTERVAL_MS, cancellationToken);
                    }
                }
                catch (NoTroopsAvailableException)
                {
                    logger.LogInfo($"[{account.AccountName}] 🚫 No troops available for farming. Exiting farming module.");
                }

                await RecordNextMarchReturnAsync(account, logger);

                logger.LogInfo($"[{account.AccountName}] 🏠 Returning to base view...");
                await locator.EnsureViewAsync(ViewType.BaseView, account.InstanceNumber);
                logger.LogInfo($"[{account.AccountName}] ✅ Farming task completed.");

                if (marchesSentSuccessfully > 0)
                {
                    userNotifications?.ShowStatus($"Farming completed: {marchesSentSuccessfully} {(marchesSentSuccessfully == 1 ? "march" : "marches")} sent", NotificationType.Success);
                }

                return new TaskExecutionDetails(true, message: $"Farming completed. Marches sent: {marchesSentSuccessfully}");
            }
            catch (BotLostException)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError($"[{account.AccountName}] Error during farming: {ex.Message}");
                return TaskExecutionDetails.Failed($"Error during farming: {ex.Message}");
            }
        }

        /// <summary>
        /// Reads the first march's timer in the world map's march panel ("Returning 00:01:31") and records when it is home.
        /// ponytail: first panel row only, wait capped at 15 min; read every row if the cap costs too many checks.
        /// </summary>
        private async Task RecordNextMarchReturnAsync(AccountSettings account, LogService logger)
        {
            var screenshot = await TakeScreenshotAsync(account.InstanceNumber, logger);
            if (screenshot == null) return;
            using var timerOcr = new OCRService(logger, new OCRConfiguration { CharacterWhitelist = "0123456789:", PageSegMode = Tesseract.PageSegMode.SingleLine });
            var text = timerOcr.ExtractBrightTextFromScreenArea(screenshot, FirstMarchTimerRect, 190);
            var timerMatch = Regex.Match(text, @"\d\d:\d\d:\d\d$"); // ignore stray characters before the time
            if (timerMatch.Success && TimeSpan.TryParseExact(timerMatch.Value, @"hh\:mm\:ss", null, out var remaining))
            {
                // The timer counts down the current leg: "Returning" = home; otherwise it ends when the march reaches the
                // tile or finishes gathering, after which the next cycle reads the following leg.
                using var statusOcr = new OCRService(logger, new OCRConfiguration { CharacterWhitelist = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz", PageSegMode = Tesseract.PageSegMode.SingleLine });
                var status = statusOcr.ExtractBrightTextFromScreenArea(screenshot, FirstMarchStatusRect, 190);
                var extra = status.Contains("Return", StringComparison.OrdinalIgnoreCase) ? TimeSpan.Zero
                    : status.Contains("Gather", StringComparison.OrdinalIgnoreCase) ? TimeSpan.FromMinutes(2) // the trip back
                    : TimeSpan.FromMinutes(1);
                // Only the first row is read; a second march (beast, intel) can be home long before it, so look again within 15 min
                var wait = remaining + extra < TimeSpan.FromMinutes(15) ? remaining + extra : TimeSpan.FromMinutes(15);
                NextMarchReturn[account.InstanceNumber] = DateTime.UtcNow + wait;
                logger.LogInfo($"[{account.AccountName}] ⏱️ First march '{status}' {remaining}; next look in {wait}");
            }
            else
            {
                NextMarchReturn.TryRemove(account.InstanceNumber, out _);
                logger.LogInfo($"[{account.AccountName}] ⏱️ No march timer on screen (read '{text}')");
            }
        }

        /// <summary>
        /// Determines how many marches are available using a simplified and robust Regex approach.
        /// </summary>
        /// <summary>
        /// Processes a single march to a specific resource target.
        /// </summary>
        private async Task<bool> ProcessSingleMarchAsync(AccountSettings account, LogService logger, CancellationToken cancellationToken, FarmingTarget target, IUserNotificationService? userNotifications = null)
        {
            if (target == null)
            {
                logger.LogError($"[{account.AccountName}] Target is null");
                return false;
            }

            // Click search icon to open resource search
            // The map's gear menu (Balanced Mode) swallows taps and swipes until the gear is tapped again
            var menuShot = await TakeScreenshotAsync(account.InstanceNumber, logger);
            if (menuShot != null)
            {
                if (_templateMatcher == null) _templateMatcher = new UnifiedTemplateMatchingService(logger);
                var (menuOpen, _, _) = _templateMatcher.MatchTemplate(menuShot, Path.Combine(ImageTemplateFolder, "balanced-mode-menu.png"),
                    account.InstanceNumber, threshold: 0.85, searchArea: new Rectangle(60, 700, 400, 140));
                if (menuOpen)
                {
                    logger.LogInfo($"[{account.AccountName}] ⚙️ Closing the map's graphics menu...");
                    await ClickRandomInRectAsync(account.InstanceNumber, logger, new Rectangle(38, 770, 20, 20));
                    await Bot.Core.Utils.Pace.Delay(800, cancellationToken);
                }
            }

            logger.LogInfo($"[{account.AccountName}] 🖱️ Clicking search icon...");
            if (!await ClickRandomInRectAsync(account.InstanceNumber, logger, SearchIconRect)) return false;
            await Task.Delay(GameCoordinates.Delays.AfterClick, cancellationToken);
            // The tap is sometimes swallowed (the map still settling after a popup) and the bot then swiped the map
            // and failed every resource. The open panel covers the icon, so while it still shows, tap it again.
            for (int retry = 0; retry < 2; retry++)
            {
                var iconShot = await TakeScreenshotAsync(account.InstanceNumber, logger);
                if (iconShot == null) break;
                if (_templateMatcher == null) _templateMatcher = new UnifiedTemplateMatchingService(logger);
                var (iconShown, _, _) = _templateMatcher.MatchTemplate(iconShot, Path.Combine(ImageTemplateFolder, "search-icon.png"),
                    account.InstanceNumber, threshold: 0.7, searchArea: new Rectangle(0, 830, 100, 90));
                if (!iconShown) break;
                logger.LogInfo($"[{account.AccountName}] 🖱️ Search panel did not open; tapping the search icon again...");
                await ClickRandomInRectAsync(account.InstanceNumber, logger, SearchIconRect);
                await Task.Delay(GameCoordinates.Delays.AfterClick, cancellationToken);
            }

            // Find and click the specific resource type
            string resourceImageName = $"{target.ResourceType.ToString().ToLower()}.png";
            if (!await FindAndClickResourceTypeAsync(account, logger, cancellationToken, resourceImageName))
            {
                return false;
            }

            // Try each level from target level down to 2. Level 1 tiles are scarce and far away, so they are
            // only searched when level 1 itself is the configured target.
            for (int currentLevel = target.Level; currentLevel >= Math.Min(2, target.Level); currentLevel--)
            {
                // Set the desired resource level
                if (!await AdjustResourceLevelAsync(account, logger, cancellationToken, currentLevel))
                {
                    return false;
                }
                
                // Search for resources at the specified level
                logger.LogInfo($"[{account.AccountName}] 🖱️ Clicking search button for Lvl {currentLevel} {target.ResourceType}...");
                if (!await ClickRandomInRectAsync(account.InstanceNumber, logger, SearchButtonArea)) return false;

                // Poll for gather button with improved detection
                bool gatherClicked = false;
                DateTime gatherStartTime = DateTime.UtcNow;

                while ((DateTime.UtcNow - gatherStartTime).TotalMilliseconds < GATHER_WAIT_TIME_MS && !cancellationToken.IsCancellationRequested)
                {
                    logger.LogInfo($"[{account.AccountName}] 👀 Looking for 'gather-button.png' for Lvl {currentLevel}...");
                    
                    var screenshot = await TakeScreenshotAsync(account.InstanceNumber, logger);
                    if (screenshot == null)
                    {
                        await Task.Delay(POLL_INTERVAL_MS, cancellationToken);
                        continue;
                    }

                    if (_templateMatcher == null) _templateMatcher = new UnifiedTemplateMatchingService(logger);
                    
                    var templatePath = Path.Combine(ImageTemplateFolder, "gather-button.png");
                    var (found, matchRect, confidence) = _templateMatcher.MatchTemplate(
                        screenshot,
                        templatePath,
                        account.InstanceNumber,
                        threshold: TEMPLATE_MATCH_THRESHOLD,
                        scales: UnifiedTemplateMatchingService.StandardScales,
                        verboseLogging: true,
                        searchArea: GatherButtonArea  // Use the refined search area
                    );

                    if (found)
                    {
                        logger.LogInfo($"[{account.AccountName}] ✅ Found gather button at {matchRect} with confidence {confidence:F3}");
                        if (await ClickRandomInRectAsync(account.InstanceNumber, logger, matchRect))
                        {
                            logger.LogInfo($"[{account.AccountName}] ✅ Clicked 'gather-button.png' for Lvl {currentLevel} after {(DateTime.UtcNow - gatherStartTime).TotalMilliseconds:F0}ms.");
                            gatherClicked = true;
                            break;
                        }
                    }

                    await Task.Delay(POLL_INTERVAL_MS, cancellationToken);
                }

                if (gatherClicked)
                {
                    // Poll for both deploy button and max march
                    DateTime startTime = DateTime.UtcNow;
                    bool deployClicked = false;
                    string deployButtonPath = Path.Combine(ImageTemplateFolder, "deploy-button.png");
                    string maxMarchPath = Path.Combine(ImageTemplateFolder, "max-march.png");
                    string noTroopsPath = Path.Combine(ImageTemplateFolder, "no-troops.png");
                    string backButtonPath = Path.Combine(_templateFolder, "..", "buttons", "deploy-back.png");
                    var maxMarchArea = new Rectangle(249, 314, 217, 49); // 249,314 to 466,363

                    // Log template details before starting detection
                    if (File.Exists(deployButtonPath))
                    {
                        using var templateMat = OpenCvSharp.Cv2.ImRead(deployButtonPath, OpenCvSharp.ImreadModes.Unchanged);
                        logger.LogInfo($"[{account.AccountName}] 🔍 Deploy button template details: Size={templateMat.Width}x{templateMat.Height}, Type={templateMat.Type()}");
                        logger.LogInfo($"[{account.AccountName}] 🔍 Deploy button search area: {DeployButtonArea}");
                    }

                    // First wait 3 seconds for deploy button
                    while ((DateTime.UtcNow - startTime).TotalMilliseconds < 3000 && !cancellationToken.IsCancellationRequested)
                    {
                        var screenshot = await TakeScreenshotAsync(account.InstanceNumber, logger);
                        if (screenshot == null)
                        {
                            await Task.Delay(POLL_INTERVAL_MS, cancellationToken);
                            continue;
                        }

                        if (_templateMatcher == null) _templateMatcher = new UnifiedTemplateMatchingService(logger);

                        // Check for deploy button
                        var (deployFound, deployRect, deployConfidence) = _templateMatcher.MatchTemplate(
                            screenshot,
                            deployButtonPath,
                            account.InstanceNumber,
                            threshold: TEMPLATE_MATCH_THRESHOLD,
                            scales: UnifiedTemplateMatchingService.StandardScales,
                            verboseLogging: true,
                            searchArea: DeployButtonArea
                        );

                        // Deploy button has priority
                        if (deployFound)
                        {
                            await SplitTroopsAsync(account, logger, cancellationToken);
                            if (await ClickRandomInRectAsync(account.InstanceNumber, logger, deployRect))
                            {
                                logger.LogInfo($"[{account.AccountName}] ✅ Clicked deploy button");
                                await Bot.Core.Utils.Pace.Delay(1500, cancellationToken);
                                await ConfirmFormationWarningAsync(account, logger, cancellationToken);
                                deployClicked = true;
                                break;
                            }
                        }

                        await Task.Delay(POLL_INTERVAL_MS, cancellationToken);
                    }

                    // If deploy button not found after 3 seconds, check for no-troops
                    if (!deployClicked)
                    {
                        logger.LogInfo($"[{account.AccountName}] 🔍 Deploy button not found after 3 seconds, checking for no-troops indicator...");
                        
                        var screenshot = await TakeScreenshotAsync(account.InstanceNumber, logger);
                        if (screenshot != null)
                        {
                            var (noTroopsFound, noTroopsRect, noTroopsConfidence) = _templateMatcher.MatchTemplate(
                                screenshot,
                                noTroopsPath,
                                account.InstanceNumber,
                                threshold: TEMPLATE_MATCH_THRESHOLD,
                                scales: UnifiedTemplateMatchingService.StandardScales,
                                verboseLogging: true
                            );

                            if (noTroopsFound)
                            {
                                logger.LogInfo($"[{account.AccountName}] ⚠️ No troops available detected at {noTroopsRect} with confidence {noTroopsConfidence:F3}. Looking for back button...");
                                
                                // Look for and click the back button
                                var (backFound, backRect, backConfidence) = _templateMatcher.MatchTemplate(
                                    screenshot,
                                    backButtonPath,
                                    account.InstanceNumber,
                                    threshold: TEMPLATE_MATCH_THRESHOLD,
                                    scales: UnifiedTemplateMatchingService.StandardScales,
                                    verboseLogging: true
                                );

                                if (backFound)
                                {
                                    if (await ClickRandomInRectAsync(account.InstanceNumber, logger, backRect))
                                    {
                                        logger.LogInfo($"[{account.AccountName}] ✅ Clicked back button. No troops available, ending farming.");
                                        await Task.Delay(GameCoordinates.Delays.AfterClick, cancellationToken);
                                        
                                        // Return a special value to indicate we should exit the farming module completely
                                        throw new NoTroopsAvailableException();
                                    }
                                }
                                else
                                {
                                    logger.LogWarning($"[{account.AccountName}] ❌ Back button not found. Attempting to continue...");
                                    return false;
                                }
                            }
                            else
                            {
                                logger.LogInfo($"[{account.AccountName}] ℹ️ No-troops indicator not found. Will now check for max-march indicator...");
                            }
                        }

                        // Continue checking for max march or other indicators for remaining time
                        logger.LogInfo($"[{account.AccountName}] 🔍 Starting max-march detection loop (will check for up to 2 more seconds)...");
                        int maxMarchCheckCount = 0;
                        while ((DateTime.UtcNow - startTime).TotalMilliseconds < 5000 && !cancellationToken.IsCancellationRequested)
                        {
                            screenshot = await TakeScreenshotAsync(account.InstanceNumber, logger);
                            if (screenshot == null)
                            {
                                logger.LogWarning($"[{account.AccountName}] ⚠️ Screenshot failed during max-march check");
                                await Task.Delay(POLL_INTERVAL_MS, cancellationToken);
                                continue;
                            }

                            maxMarchCheckCount++;
                            logger.LogInfo($"[{account.AccountName}] 🔍 Checking for max-march.png (attempt {maxMarchCheckCount}) in area {maxMarchArea}...");
                            
                            // Check for max march
                            var (maxMarchFound, maxMarchRect, maxMarchConfidence) = _templateMatcher.MatchTemplate(
                                screenshot,
                                maxMarchPath,
                                account.InstanceNumber,
                                threshold: TEMPLATE_MATCH_THRESHOLD,
                                scales: UnifiedTemplateMatchingService.StandardScales,
                                verboseLogging: true,
                                searchArea: maxMarchArea
                            );

                            // If max march is found but no deploy button, handle max march case
                            if (maxMarchFound)
                            {
                                logger.LogInfo($"[{account.AccountName}] ⚠️ Found max march indicator at {maxMarchRect} with confidence {maxMarchConfidence:F3}");
                                // Click the specific coordinate for max march using a small rectangle around the point
                                var maxMarchClickRect = new Rectangle(642 - 5, 338 - 5, 10, 10);
                                if (await ClickRandomInRectAsync(account.InstanceNumber, logger, maxMarchClickRect))
                                {
                                    logger.LogInfo($"[{account.AccountName}] ✅ Clicked max march coordinate (642,338). All marches are full!");
                                    return false; // No more marches available
                                }
                            }
                            else
                            {
                                var elapsedMs = (DateTime.UtcNow - startTime).TotalMilliseconds;
                                logger.LogInfo($"[{account.AccountName}] ℹ️ Max-march not found yet (elapsed: {elapsedMs:F0}ms of 5000ms)");
                            }

                            await Task.Delay(POLL_INTERVAL_MS, cancellationToken);
                        }
                        
                        logger.LogInfo($"[{account.AccountName}] ⏱️ Max-march detection timeout reached (5 seconds total). Neither deploy button nor max-march indicator found.");
                        // With two emulators busy, the deploy screen can take longer than 5 s to load: keep looking a little
                        byte[]? noDeploy = null;
                        for (int look = 0; look < 6 && !deployClicked; look++)
                        {
                            await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                            noDeploy = await TakeScreenshotAsync(account.InstanceNumber, logger);
                            if (noDeploy == null) continue;
                            var (lateDeploy, lateRect, _) = _templateMatcher.MatchTemplate(noDeploy, deployButtonPath, account.InstanceNumber,
                                threshold: TEMPLATE_MATCH_THRESHOLD, scales: UnifiedTemplateMatchingService.StandardScales, searchArea: DeployButtonArea);
                            if (lateDeploy) await SplitTroopsAsync(account, logger, cancellationToken);
                            if (lateDeploy && await ClickRandomInRectAsync(account.InstanceNumber, logger, lateRect))
                            {
                                logger.LogInfo($"[{account.AccountName}] ✅ Deploy screen loaded late; clicked deploy button");
                                deployClicked = true;
                            }
                        }
                    }

                    if (!deployClicked)
                    {
                        // A missed Gather tap leaves the tile card open (and the queue may not be full): tap it once more
                        var card = await TakeScreenshotAsync(account.InstanceNumber, logger);
                        var gatherPath = Path.Combine(ImageTemplateFolder, "gather-button.png");
                        var (cardOpen, cardRect, _) = card == null ? (false, Rectangle.Empty, 0.0) : _templateMatcher.MatchTemplate(card, gatherPath, account.InstanceNumber,
                            threshold: TEMPLATE_MATCH_THRESHOLD, scales: UnifiedTemplateMatchingService.StandardScales, searchArea: GatherButtonArea);
                        if (cardOpen)
                        {
                            logger.LogInfo($"[{account.AccountName}] Gather card still open; tapping Gather again");
                            await ClickRandomInRectAsync(account.InstanceNumber, logger, cardRect);
                            await Bot.Core.Utils.Pace.Delay(2500, cancellationToken);
                            var retry = await TakeScreenshotAsync(account.InstanceNumber, logger);
                            var (retryDeploy, retryRect, _) = retry == null ? (false, Rectangle.Empty, 0.0) : _templateMatcher.MatchTemplate(retry, deployButtonPath, account.InstanceNumber,
                                threshold: TEMPLATE_MATCH_THRESHOLD, scales: UnifiedTemplateMatchingService.StandardScales, searchArea: DeployButtonArea);
                            if (retryDeploy && await ClickRandomInRectAsync(account.InstanceNumber, logger, retryRect))
                                deployClicked = true;
                            else if (retry != null && _templateMatcher.MatchTemplate(retry, gatherPath, account.InstanceNumber,
                                threshold: TEMPLATE_MATCH_THRESHOLD, searchArea: GatherButtonArea).found)
                                await PressBackAsync(account.InstanceNumber, logger); // close the card rather than leave it for recovery
                        }
                    }

                    if (!deployClicked)
                    {
                        // Keep what the game showed instead, to teach the bot this screen
                        var noDeploy = await TakeScreenshotAsync(account.InstanceNumber, logger);
                        if (noDeploy != null)
                        {
                            var debugDir = Path.Combine(AppContext.BaseDirectory, "logs", "screenshots");
                            Directory.CreateDirectory(debugDir);
                            await File.WriteAllBytesAsync(Path.Combine(debugDir, $"farming-no-deploy-{account.InstanceNumber}.png"), noDeploy);
                        }
                        // Gather with every march queue busy just returns to the map (its notice fades in ~2s);
                        // lower levels and other resources would fail the same way, so end farming for this cycle
                        logger.LogInfo($"[{account.AccountName}] 🚫 No deploy screen after Gather: march queue is full.");
                        // Newer clients show the "March Queue" upsell (Research / Activate VIP / Buy) instead: only its X is safe
                        if (await TakeScreenshotAsync(account.InstanceNumber, logger) is { } upsell
                            && new OCRService(logger).ExtractTextFromScreenArea(upsell, new Rectangle(200, 315, 320, 55)).Contains("March"))
                        {
                            logger.LogInfo($"[{account.AccountName}] Closing the March Queue popup");
                            await ClickAsync(account.InstanceNumber, logger, new Point(642, 340));
                            await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                        }
                        // The resource search panel stays open and hides the map button: Back closes it
                        await PressBackAsync(account.InstanceNumber, logger);
                        await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                        throw new NoTroopsAvailableException();
                    }

                    if (deployClicked)
                    {
                        await Task.Delay(GameCoordinates.Delays.AfterConfirm, cancellationToken);
                        return true;
                    }
                }

                if (currentLevel > 1)
                {
                    logger.LogInfo($"[{account.AccountName}] ℹ️ No gather button found for Lvl {currentLevel}, trying Lvl {currentLevel - 1}...");
                }
            }

            logger.LogWarning($"[{account.AccountName}] ⚠️ Could not find any gatherable resources from level {target.Level} down to {Math.Min(2, target.Level)}.");
            return false;
        }

        /// <summary>
        /// Searches for and clicks a specific resource type in the resource list using polling detection.
        /// </summary>
        private async Task<bool> FindAndClickResourceTypeAsync(AccountSettings account, LogService logger, CancellationToken cancellationToken, string resourceImageName)
        {
            // Check if we're looking for stone or iron
            bool isLaterResource = resourceImageName.Contains("stone") || resourceImageName.Contains("iron");

            // Get resource-specific scales - most resource icons are the same size
            double[] resourceScales = new[] { 1.0, 0.95, 1.05 };

            for (int scrollAttempt = 0; scrollAttempt < 3; scrollAttempt++)
            {
                // For stone or iron, swipe first before looking
                if (isLaterResource && scrollAttempt == 0)
                {
                    logger.LogInfo($"[{account.AccountName}] 📜 Resource is {resourceImageName}, swiping first to reach later resources...");
                    Point swipeStart = new Point(600, ResourceSwipeY);
                    Point swipeEnd = new Point(120, ResourceSwipeY);
                    await SwipeAsync(account.InstanceNumber, logger, swipeStart, swipeEnd, 1000);
                    await Task.Delay(POLL_INTERVAL_MS, cancellationToken);
                }

                var startTime = DateTime.UtcNow;
                logger.LogInfo($"[{account.AccountName}] 👀 Looking for '{resourceImageName}' (attempt {scrollAttempt + 1}/3)...");

                while ((DateTime.UtcNow - startTime).TotalMilliseconds < MAX_WAIT_TIME_MS && !cancellationToken.IsCancellationRequested)
                {
                    var screenshot = await TakeScreenshotAsync(account.InstanceNumber, logger);
                    if (screenshot == null)
                    {
                        await Task.Delay(POLL_INTERVAL_MS, cancellationToken);
                        continue;
                    }

                    if (_templateMatcher == null) _templateMatcher = new UnifiedTemplateMatchingService(logger);
                    
                    var resourcePath = Path.Combine(ImageTemplateFolder, resourceImageName);
                    var (found, matchRect, confidence) = _templateMatcher.MatchTemplate(
                        screenshot,
                        resourcePath,
                        account.InstanceNumber,
                        threshold: 0.8, // real icons score 0.91+; beasts on the same bar reach 0.66
                        scales: resourceScales,
                        verboseLogging: true,
                        searchArea: ResourceScrollArea
                    );

                    if (found)
                    {
                        logger.LogInfo($"[{account.AccountName}] ✅ Found '{resourceImageName}' at {matchRect} with confidence {confidence:F3}");
                        // Try clicking multiple times with small delays
                        for (int clickAttempt = 0; clickAttempt < 2; clickAttempt++)
                        {
                            if (await ClickRandomInRectAsync(account.InstanceNumber, logger, matchRect))
                            {
                                logger.LogInfo($"[{account.AccountName}] ✅ Clicked '{resourceImageName}' after {(DateTime.UtcNow - startTime).TotalMilliseconds:F0}ms.");
                                logger.LogInfo($"[{account.AccountName}] ⏳ Waiting 500ms for UI to update before OCR...");
                                await Bot.Core.Utils.Pace.Delay(500, cancellationToken); // Wait 0.5 seconds for OCR accuracy
                                return true;
                            }
                            await Task.Delay(POLL_INTERVAL_MS, cancellationToken);
                        }
                    }

                    await Task.Delay(POLL_INTERVAL_MS, cancellationToken);
                }
                
                if (scrollAttempt < 2)
                {
                    // Don't swipe on first attempt for stone/iron since we already did
                    if (!(isLaterResource && scrollAttempt == 0))
                    {
                        logger.LogInfo($"[{account.AccountName}] 📜 Resource not found after {MAX_WAIT_TIME_MS}ms. Scrolling resource list...");
                        Point swipeStart = new Point(600, ResourceSwipeY);
                        Point swipeEnd = new Point(120, ResourceSwipeY);
                        await SwipeAsync(account.InstanceNumber, logger, swipeStart, swipeEnd, 1000);
                        await Task.Delay(POLL_INTERVAL_MS, cancellationToken);
                    }
                }
            }
            logger.LogError($"[{account.AccountName}] ❌ Failed to find '{resourceImageName}' after all scroll attempts.");
            // Keep what the search bar looked like, to refresh the template when the game's art changes
            var notFound = await TakeScreenshotAsync(account.InstanceNumber, logger);
            if (notFound != null)
            {
                var debugDir = Path.Combine(AppContext.BaseDirectory, "logs", "screenshots");
                Directory.CreateDirectory(debugDir);
                var debugPath = Path.Combine(debugDir, $"farming-not-found-{Path.GetFileNameWithoutExtension(resourceImageName)}-{account.InstanceNumber}.png");
                await File.WriteAllBytesAsync(debugPath, notFound);
                logger.LogInfo($"[{account.AccountName}] Saved the resource bar to {debugPath}");
            }
            return false;
        }

        /// <summary>
        /// Adjusts the resource level using a robust OCR-first approach with a fallback.
        /// </summary>
        private async Task<bool> AdjustResourceLevelAsync(AccountSettings account, LogService logger, CancellationToken cancellationToken, int desiredLevel)
        {
            if (desiredLevel < 1 || desiredLevel > 8) {
                logger.LogError($"[{account.AccountName}] Invalid resource level: {desiredLevel}");
                return false;
            }

            // Define the OCR capture rectangle for the level number
            var numberOnlyRect = new Rectangle(589, 1034, 35, 34);

            // 2. Create an OCR config that ONLY looks for single digits.
            // Create a specialized OCR config for level detection
            var levelOcrConfig = new OCRConfiguration { 
                ScaleFactor = 4,
                AdaptiveC = 5,  // Reduced from 10 to match AutoHuntTask
                MedianBlurKernelSize = 1,
                CharacterWhitelist = "12345678",  // Only expecting level numbers 1-8
                PageSegMode = Tesseract.PageSegMode.SingleChar  // We're only looking for one character
            };
            using var levelOcr = new OCRService(logger, levelOcrConfig);
            
            var screenshot = await TakeScreenshotAsync(account.InstanceNumber, logger);
            if (screenshot == null) return false;

            // 3. Use the new tight rectangle and specialized OCR service.
            logger.LogInfo($"[{account.AccountName}] Running OCR on rectangle: X={numberOnlyRect.X}, Y={numberOnlyRect.Y}, Width={numberOnlyRect.Width}, Height={numberOnlyRect.Height}");
            logger.LogInfo($"[{account.AccountName}] OCR Configuration: ScaleFactor={levelOcrConfig.ScaleFactor}, AdaptiveC={levelOcrConfig.AdaptiveC}, MedianBlur={levelOcrConfig.MedianBlurKernelSize}");
            string ocrText = levelOcr.ExtractTextFromScreenArea(screenshot, numberOnlyRect);
            logger.LogInfo($"[{account.AccountName}] OCR text for level: '{ocrText}' (Length: {ocrText?.Length ?? 0})");

            // 4. Try to parse the level, but don't fail if OCR fails
            if (!string.IsNullOrEmpty(ocrText))
            {
                var match = Regex.Match(ocrText, @"\d");
                if (match.Success && int.TryParse(match.Value, out int currentLevel))
                {
                    logger.LogInfo($"[{account.AccountName}] Detected current level: {currentLevel}");
                    int clicksNeeded = desiredLevel - currentLevel;

                    if (clicksNeeded == 0) {
                        logger.LogInfo($"[{account.AccountName}] Already at desired level {desiredLevel}.");
                        return true;
                    }

                    var buttonToClick = clicksNeeded > 0 ? LevelPlusButtonRect : LevelMinusButtonRect;
                    string direction = clicksNeeded > 0 ? "Increasing" : "Decreasing";
                    
                    logger.LogInfo($"[{account.AccountName}] {direction} level from {currentLevel} to {desiredLevel}...");
                    for (int i = 0; i < Math.Abs(clicksNeeded); i++)
                    {
                        if (cancellationToken.IsCancellationRequested) return false;
                        if (!await ClickRandomInRectAsync(account.InstanceNumber, logger, buttonToClick)) return false;
                        await Bot.Core.Utils.Pace.Delay(100, cancellationToken);
                    }
                    return true;
                }
            }

            // --- Fallback if OCR fails ---
            logger.LogInfo($"[{account.AccountName}] OCR detection failed. Using reliable click method to set level {desiredLevel}.");
            
            // First reset to level 1 to ensure we start from a known state
            for (int i = 0; i < 7; i++) {
                if (!await ClickRandomInRectAsync(account.InstanceNumber, logger, LevelMinusButtonRect)) return false;
                await Bot.Core.Utils.Pace.Delay(100, cancellationToken);
            }
            
            // Then click up to desired level
            for (int i = 0; i < desiredLevel - 1; i++) {
                if (!await ClickRandomInRectAsync(account.InstanceNumber, logger, LevelPlusButtonRect)) return false;
                await Bot.Core.Utils.Pace.Delay(100, cancellationToken);
            }
            
            logger.LogInfo($"[{account.AccountName}] Successfully set level to {desiredLevel} using click method.");
            return true;
        }

        protected override Task OnInitializeAsync(LogService logger, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        private AutoHuntSettings GetAutoHuntSettings(AccountSettings account)
        {
            if (!account.TaskSettings.TryGetValue("AutoHunt", out var settingsJson))
            {
                return new AutoHuntSettings();
            }

            try
            {
                return JsonSerializer.Deserialize<AutoHuntSettings>(settingsJson)
                    ?? new AutoHuntSettings();
            }
            catch
            {
                return new AutoHuntSettings();
            }
        }

        private async Task<bool> FindAndClickImageWithTimeoutAsync(string imageName, int instanceNumber, LogService logger, double threshold, int timeoutSeconds, bool useEnhancedMatching, Rectangle? searchArea, CancellationToken cancellationToken)
        {
            var timeoutMs = timeoutSeconds * 1000;
            var endTime = DateTime.UtcNow.AddMilliseconds(timeoutMs);

            while (DateTime.UtcNow < endTime)
            {
                if (cancellationToken.IsCancellationRequested)
                    return false;

                try
                {
                    var screenshot = await TakeScreenshotAsync(instanceNumber, logger);
                    if (screenshot == null)
                    {
                        await Bot.Core.Utils.Pace.Delay(200, cancellationToken);
                        continue;
                    }

                    if (_templateMatcher == null) _templateMatcher = new UnifiedTemplateMatchingService(logger);
                    var templatePath = Path.Combine(ImageTemplateFolder, imageName);

                    var (found, matchRect, confidence) = _templateMatcher.MatchTemplate(
                        screenshot,
                        templatePath,
                        instanceNumber,
                        threshold,
                        scales: useEnhancedMatching ? UnifiedTemplateMatchingService.StandardScales : new[] { 1.0 },
                        verboseLogging: false,
                        searchArea: searchArea
                    );

                    logger.LogInfo($"Found '{imageName}' with confidence: {confidence:F3}");

                    if (found)
                    {
                        if (await ClickRandomInRectAsync(instanceNumber, logger, matchRect))
                        {
                            logger.LogInfo($"Successfully clicked {imageName}");
                            return true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError($"Error in FindAndClickImageWithTimeoutAsync: {ex.Message}");
                }

                // Wait 200ms before trying again
                await Bot.Core.Utils.Pace.Delay(200, cancellationToken);
            }

            logger.LogWarning($"Could not find '{imageName}' within {timeoutSeconds} seconds");
            return false;
        }

        private async Task CheckAndActivateGatheringBoostAsync(AccountSettings account, LogService logger, CancellationToken cancellationToken)
        {
            try
            {
                // Check if gathering boost is enabled
                if (!account.FarmingBoostSettings.EnableGatherBoost)
                {
                    logger.LogInfo($"[{account.AccountName}] 📊 Gathering boost is disabled, skipping boost check");
                    return;
                }

                logger.LogInfo($"[{account.AccountName}] 🚀 Gathering boost enabled ({account.FarmingBoostSettings.SelectedBoostDuration}), checking boost status...");

                // Step 1: Click boost icon in area 0,83 111,187
                var boostIconArea = new Rectangle(0, 83, 111, 104); // width = 111-0=111, height = 187-83=104
                logger.LogInfo($"[{account.AccountName}] 🔍 Looking for boost-icon.png...");

                if (await FindAndClickImageWithTimeoutAsync("boost-icon.png", account.InstanceNumber, logger,
                    threshold: 0.6, timeoutSeconds: 3, useEnhancedMatching: false, searchArea: boostIconArea, cancellationToken: cancellationToken))
                {
                    logger.LogInfo($"[{account.AccountName}] ✅ Found and clicked boost icon");
                    await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);

                    // Step 2: Click around 517,120 with random variation
                    var clickPoint = new Point(517 + new Random().Next(-3, 4), 120 + new Random().Next(-3, 4));
                    logger.LogInfo($"[{account.AccountName}] 🖱️ Clicking boost area at ({clickPoint.X}, {clickPoint.Y})...");

                    if (await ClickAsync(account.InstanceNumber, logger, clickPoint))
                    {
                        await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);

                        // Step 3: Look for gather-boost.png and check timer
                        logger.LogInfo($"[{account.AccountName}] 🔍 Looking for gather-boost.png...");

                        if (await WaitForImageAsync("gather-boost.png", account.InstanceNumber, logger, timeoutMs: 3000, cancellationToken: cancellationToken))
                        {
                            logger.LogInfo($"[{account.AccountName}] ✅ Found gather-boost interface");

                            // Step 4: Use OCR to check for existing timer in area 311,593 485,632
                            var timerArea = new Rectangle(311, 593, 174, 39); // width = 485-311=174, height = 632-593=39
                            await CheckGatherBoostTimerAsync(account, logger, timerArea, cancellationToken);
                        }
                        else
                        {
                            logger.LogWarning($"[{account.AccountName}] ⚠️ Could not find gather-boost interface, skipping boost activation");
                        }

                        // Step 5: Return to map view by clicking back button
                        var backButtonArea = new Rectangle(48, 39, 10, 10);
                        await ClickBackButtonAndEnsureMapViewAsync(account, logger, backButtonArea, cancellationToken);
                    }
                    else
                    {
                        logger.LogWarning($"[{account.AccountName}] ⚠️ Failed to click boost area");
                    }
                }
                else
                {
                    logger.LogInfo($"[{account.AccountName}] ℹ️ Boost icon not found, boost may already be active or unavailable");
                }
            }
            catch (Exception ex)
            {
                logger.LogError($"[{account.AccountName}] ❌ Error during boost activation: {ex.Message}");
            }
        }

        private async Task CheckGatherBoostTimerAsync(AccountSettings account, LogService logger, Rectangle timerArea, CancellationToken cancellationToken)
        {
            try
            {
                // Take screenshot for OCR
                var screenshot = await TakeScreenshotAsync(account.InstanceNumber, logger);
                if (screenshot == null)
                {
                    logger.LogWarning($"[{account.AccountName}] ⚠️ Failed to take screenshot for timer check");
                    return;
                }

                // Create OCR config for timer detection
                var timerOcrConfig = new OCRConfiguration
                {
                    CharacterWhitelist = "0123456789:",
                    ScaleFactor = 3,
                    PageSegMode = Tesseract.PageSegMode.SingleLine
                };

                using var ocrService = new OCRService(logger, timerOcrConfig);
                string detectedText = ocrService.ExtractTextFromScreenArea(screenshot, timerArea);

                logger.LogInfo($"[{account.AccountName}] 📝 OCR detected timer text: '{detectedText}'");

                // Check if we detected a valid timer format (HH:MM:SS)
                var timePattern = @"^\d{1,2}:\d{2}:\d{2}$";
                if (Regex.IsMatch(detectedText.Trim(), timePattern))
                {
                    logger.LogInfo($"[{account.AccountName}] ⏰ Active boost detected with timer: {detectedText.Trim()}");

                    // Click back button and exit - boost already active
                    var backButtonArea = new Rectangle(53, 38, 10, 10);
                    await ClickBackButtonAndEnsureMapViewAsync(account, logger, backButtonArea, cancellationToken);
                    return;
                }

                logger.LogInfo($"[{account.AccountName}] ⚠️ No active boost timer detected, attempting to activate boost...");

                // Click where we checked for timer to activate boost selection
                var timerClickPoint = new Point(timerArea.X + timerArea.Width / 2, timerArea.Y + timerArea.Height / 2);
                await ClickAsync(account.InstanceNumber, logger, timerClickPoint);
                await Bot.Core.Utils.Pace.Delay(500, cancellationToken);

                // Determine which use button to look for based on boost duration setting
                Rectangle useButtonArea;
                string boostType;

                if (account.FarmingBoostSettings.SelectedBoostDuration == BoostDuration.EightHour)
                {
                    // Expanded 8-hour use button area - added 30px padding on all sides
                    useButtonArea = new Rectangle(467, 665, 242, 146); // original: 497,695,182,86 -> expanded by 30px each side
                    boostType = "8-hour";
                }
                else // TwentyFourHour
                {
                    // Expanded 24-hour use button area - added 30px padding on all sides
                    useButtonArea = new Rectangle(469, 817, 240, 142); // original: 499,847,180,82 -> expanded by 30px each side
                    boostType = "24-hour";
                }

                logger.LogInfo($"[{account.AccountName}] 🔍 Looking for {boostType} use button...");


                if (await FindAndClickImageWithTimeoutAsync("use-button.png", account.InstanceNumber, logger,
                    threshold: 0.6, timeoutSeconds: 3, useEnhancedMatching: false, searchArea: useButtonArea, cancellationToken: cancellationToken))
                {
                    logger.LogInfo($"[{account.AccountName}] ✅ Successfully clicked {boostType} use button");
                    await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);

                    // Check for timer again after activation
                    using var ocrService2 = new OCRService(logger, timerOcrConfig);
                    var screenshot2 = await TakeScreenshotAsync(account.InstanceNumber, logger);
                    if (screenshot2 != null)
                    {
                        string newTimerText = ocrService2.ExtractTextFromScreenArea(screenshot2, timerArea);
                        logger.LogInfo($"[{account.AccountName}] 📝 Timer after activation: '{newTimerText}'");

                        if (Regex.IsMatch(newTimerText.Trim(), timePattern))
                        {
                            logger.LogInfo($"[{account.AccountName}] ✅ Boost successfully activated with timer: {newTimerText.Trim()}");
                        }
                        else
                        {
                            logger.LogWarning($"[{account.AccountName}] ⚠️ Boost not activated (no boost item?)");
                            if (account.FarmingBoostSettings.BuyWithGems) await HandleBoostPurchaseAsync(account, logger, cancellationToken);
                        }
                    }
                }
                else
                {
                    logger.LogWarning($"[{account.AccountName}] ⚠️ Could not find {boostType} use button");
                    if (account.FarmingBoostSettings.BuyWithGems) await HandleBoostPurchaseAsync(account, logger, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                logger.LogError($"[{account.AccountName}] ❌ Error checking boost timer: {ex.Message}");
            }
        }

        // Last gem purchase per instance: a failed timer read after buying must not make the next cycle buy again
        private static readonly ConcurrentDictionary<int, DateTime> _lastBoostPurchase = new();

        private async Task HandleBoostPurchaseAsync(AccountSettings account, LogService logger, CancellationToken cancellationToken)
        {
            try
            {
                var period = TimeSpan.FromHours((int)account.FarmingBoostSettings.SelectedBoostDuration);
                if (_lastBoostPurchase.TryGetValue(account.InstanceNumber, out var last) && DateTime.UtcNow - last < period)
                {
                    logger.LogInfo($"[{account.AccountName}] 💎 Boost already bought {(DateTime.UtcNow - last).TotalHours:F1} h ago, not buying again");
                    return;
                }
                logger.LogInfo($"[{account.AccountName}] 💎 Attempting to purchase boost with gems...");

                // Look for buy-gather button
                if (await FindAndClickImageWithTimeoutAsync("buy-gather.png", account.InstanceNumber, logger,
                    threshold: 0.6, timeoutSeconds: 3, useEnhancedMatching: false, searchArea: null, cancellationToken: cancellationToken))
                {
                    logger.LogInfo($"[{account.AccountName}] ✅ Found and clicked buy-gather button");
                    await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);

                    // Look for gems-buy button
                    if (await FindAndClickImageWithTimeoutAsync("gems-buy.png", account.InstanceNumber, logger,
                        threshold: 0.6, timeoutSeconds: 3, useEnhancedMatching: false, searchArea: null, cancellationToken: cancellationToken))
                    {
                        _lastBoostPurchase[account.InstanceNumber] = DateTime.UtcNow;
                        logger.LogInfo($"[{account.AccountName}] ✅ Successfully purchased boost with gems");
                        await Bot.Core.Utils.Pace.Delay(1000, cancellationToken);
                    }
                    else
                    {
                        logger.LogWarning($"[{account.AccountName}] ⚠️ Could not find gems-buy button");
                    }
                }
                else
                {
                    logger.LogWarning($"[{account.AccountName}] ⚠️ Could not find buy-gather button");
                }
            }
            catch (Exception ex)
            {
                logger.LogError($"[{account.AccountName}] ❌ Error during boost purchase: {ex.Message}");
            }
        }

        /// <summary>
        /// Clicks back button and ensures we're in map view, retrying if necessary
        /// </summary>
        private async Task ClickBackButtonAndEnsureMapViewAsync(AccountSettings account, LogService logger, Rectangle backButtonArea, CancellationToken cancellationToken)
        {
            const int maxRetries = 3;
            int attempts = 0;

            while (attempts < maxRetries)
            {
                attempts++;
                logger.LogInfo($"[{account.AccountName}] 🖱️ Clicking back button (attempt {attempts}/{maxRetries}) to return to map...");

                await ClickRandomInRectAsync(account.InstanceNumber, logger, backButtonArea);
                await Bot.Core.Utils.Pace.Delay(1000, cancellationToken); // Wait 1 second as requested

                // Check if we're in map view by looking for map-view indicators
                if (await CheckIfInMapViewAsync(account.InstanceNumber, logger, cancellationToken))
                {
                    logger.LogInfo($"[{account.AccountName}] ✅ Successfully returned to map view");
                    return;
                }

                logger.LogWarning($"[{account.AccountName}] ⚠️ Not in map view after clicking back button, attempt {attempts}/{maxRetries}");

                if (attempts < maxRetries)
                {
                    await Bot.Core.Utils.Pace.Delay(500, cancellationToken); // Brief delay before retry
                }
            }

            logger.LogError($"[{account.AccountName}] ❌ Failed to return to map view after {maxRetries} attempts");
        }

        /// <summary>
        /// Checks if we're currently in map view by looking for map-specific UI elements
        /// </summary>
        private async Task<bool> CheckIfInMapViewAsync(int instanceNumber, LogService logger, CancellationToken cancellationToken)
        {
            try
            {
                var screenshot = await TakeScreenshotAsync(instanceNumber, logger);
                if (screenshot == null) return false;

                // Use the existing map-view.png template from locator folder
                var mapViewTemplatePath = Path.Combine(AppContext.BaseDirectory, "templates", "images", "locator", "map-view.png");
                var (mapViewFound, _, confidence) = _templateMatcher.MatchTemplate(
                    screenshot,
                    mapViewTemplatePath,
                    instanceNumber,
                    threshold: 0.6
                );

                if (mapViewFound)
                {
                    logger.LogInfo($"Map view detected with confidence: {confidence:F3}");
                    return true;
                }

                // Fallback: Look for gather-button as a map indicator (this exists in farming folder)
                var gatherButtonArea = new Rectangle(610, 1185, 80, 80);
                var (gatherFound, _, gatherConfidence) = _templateMatcher.MatchTemplate(
                    screenshot,
                    Path.Combine(ImageTemplateFolder, "gather-button.png"),
                    instanceNumber,
                    threshold: 0.6,
                    searchArea: gatherButtonArea
                );

                if (gatherFound)
                {
                    logger.LogInfo($"Gather button detected with confidence: {gatherConfidence:F3}");
                    return true;
                }

                logger.LogInfo($"Map view not detected (map-view confidence: {confidence:F3}, gather-button confidence: {gatherConfidence:F3})");
                return false;
            }
            catch (Exception ex)
            {
                logger.LogError($"Error checking map view: {ex.Message}");
                return false; // Assume not in map view if check fails
            }
        }
    }
}