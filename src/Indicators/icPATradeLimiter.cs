// =========================================================================================
// Tool Name:    icPA - Trade Limiter
// Class:        icPATradeLimiter
// Category:     Indicator
// Version:      3.1.0
// Platform:     NinjaTrader 8.0+
// Author:       Istvan Cebrian
// Brand:        icPriceAction
// Website:      https://icpriceaction.com
// Repository:   https://github.com/icPriceAction/trade-limiter
// YouTube:      https://youtube.com/@icPriceAction
//
// License:      Free for personal trading use. Commercial resale, redistribution,
//               or repackaging is strictly prohibited. See LICENSE in official repository.
//
// Description:  Session discipline dashboard that counts your trades, win/loss streaks and
//               realized P&L from the Chart Trader account's fills, warns before limits, and shows
//               clear on-chart stop messages. Visual and audible only: it never touches orders.
//
// Changelog:
//   v3.1.0 (2026-12-23) - Tracks the account selected in this chart's Chart Trader and follows it
//                           when you switch; each account gets its own counts and limits, rebuilt
//                           from that account's fills. "Account Name" is now "Fallback Account",
//                           used only when Chart Trader's account can't be read.
//   v3.1.0 (2026-12-23) - New "Ignored Accounts": accounts on this list are not tracked and the
//                           dashboard shows "Ignored, no limits".
//   v3.0.0 (2026-12-22) - BREAKING: all order blocking removed (Block Entries After Limit, Block
//                           Entries Outside Window, Block Entries During Cooldown). The tool is now
//                           visual and audible only and never cancels or submits orders.
//   v3.0.0 (2026-12-22) - New "Count Only Trades In Window": each chart counts only trades opened
//                           inside its own trade window, so two charts can run separate rule sets.
//   v3.0.0 (2026-12-22) - New "Dollar Limits Scope": per-window (default) or whole-session dollar
//                           limits when counting only in-window trades.
//   v3.0.0 (2026-12-22) - With window-only counting, a chart shows "Window closed" once its window
//                           ends; settings that don't apply are hidden in the settings panel.
//   v3.0.0 (2026-12-22) - Bottom dashboard positions now sit above the time axis, measured from the
//                           price panel, so they line up with other icPA chart toolbars.
//   v2.3.2 (2023-09-23) - Initial public release. Cleaned and optimized by icPriceAction.
//   v2.3.1 (date unknown) - Loss cooldown with countdown and optional entry blocking; a blocked
//                           fill is undone only once across several charts; blocked limit-order
//                           cancels retry, plus a once-a-second sweep.
//   v2.3.0 (date unknown) - Limits use realized P&L only (open P&L is display-only and turns amber
//                           when closing would breach the max loss); chart dimming; blocking-only
//                           enforcement that never closes held positions; optional win-streak
//                           warning; reason-coloured limit message; window follows Playback clock.
//   v2.2.0 (date unknown) - Redesigned dashboard (Dark/Light/Custom themes, compact mode, progress
//                           bars); trade window with its own time zone; early warnings with sound.
//   v2.1.0 (date unknown) - Per-instrument session P&L from own fills (or account-wide P&L);
//                           SessionIterator session start; thread-safe state; latched limits;
//                           optional entry blocking after the limit and outside the trade window.
// =========================================================================================

#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Serialization;
using NinjaTrader.Cbi;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.Gui.SuperDom;
using NinjaTrader.Gui.Tools;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
using NinjaTrader.Core.FloatingPoint;
#endregion

// ---------------------------------------------------------
// Custom drop-downs are declared OUTSIDE the namespace.
// Prefixed "icPATL_" so they never clash with other scripts
// (including the private CustomTradeLimit build).
// ---------------------------------------------------------
public enum icPATL_LimitMode
{
	Quantity,
	Dollar,
	Either
}

public enum icPATL_BoxPosition
{
	TopLeft,
	TopCenter,
	TopRight,
	BottomLeft,
	BottomCenter,
	BottomRight
}

public enum icPATL_Theme
{
	Dark,
	Light,
	Custom
}

public enum icPATL_WindowTimeZone
{
	USEastern,
	USCentral,
	USPacific,
	London,
	CentralEurope,
	Tokyo,
	Sydney,
	NinjaTraderSetting
}

public enum icPATL_DollarScope
{
	PerWindow,
	WholeSession
}

namespace NinjaTrader.NinjaScript.Indicators.icPA
{
	// Hides settings that don't apply to the current choices (see icPATradeLimiterConverter below)
	[TypeConverter("NinjaTrader.NinjaScript.Indicators.icPA.icPATradeLimiterConverter")]
	public class icPATradeLimiter : Indicator
	{
		private const string LogPrefix = "icPA Trade Limiter: ";

		// --- Account selection ---
		private readonly object accountLock = new object();
		private volatile Account myAccount;					// account being tracked (Chart Trader or fallback)
		private Account fallbackAccount;					// from the Fallback Account setting
		private Account subscribedAccount;					// guarded by accountLock
		private volatile bool usingFallback = true;
		private volatile bool isIgnored = false;
		private volatile bool isLive = false;
		private HashSet<string> ignoredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		private NinjaTrader.Gui.Tools.AccountSelector chartTraderSelector;	// UI-thread only
		private DateTime nextSelectorSearch = DateTime.MinValue;			// UI-thread only
		private static readonly System.Reflection.PropertyInfo DisplayNameProp = typeof(Account).GetProperty("DisplayName");
		private SessionIterator sessionIterator;
		private readonly object stateLock = new object();

		// --- Session counters (guarded by stateLock) ---
		private int totalTrades = 0;
		private int consecWins = 0;
		private int consecLosses = 0;
		private double sessionNetPnl = 0.0;			// counted trades only (in-window trades when window-only counting is on)
		private double sessionNetPnlAll = 0.0;		// every trade closed this session
		private bool limitReached = false;
		private LimitKind limitKind = LimitKind.None;

		// Why the session limit latched - decides the message tone (negative / positive / neutral)
		private enum LimitKind { None, MaxLoss, LossStreak, ProfitTarget, WinStreak, MaxTrades }
		private double displayRealized = 0.0;
		private double displayUnrealized = 0.0;
		private double displayLossUsed = 0.0;
		private string displayWarning = "";

		// --- Position math (guarded by stateLock) ---
		private int currentQty = 0;
		private double avgPrice = 0.0;
		private double posGrossPnl = 0.0;
		private double posCommission = 0.0;
		private DateTime posOpenTime = DateTime.MinValue;	// time of the fill that opened the current position

		// --- System state ---
		private DateTime currentSessionStartTime = DateTime.MinValue;
		private double lastPrice = 0.0;
		private volatile bool isReady = false;
		private volatile bool isTerminated = false;
		private bool rebuildDone = false;
		private bool isRebuilding = false;
		private TimeZoneInfo windowTz = null;
		private readonly BoundedIdSet processedExecutionIds = new BoundedIdSet(20000);	// guarded by stateLock
		private readonly List<Execution> pendingLiveFills = new List<Execution>();		// guarded by stateLock

		private DateTime cooldownUntil = DateTime.MinValue;	// guarded by stateLock

		// --- UI-thread only ---
		private Dispatcher uiDispatcher;
		private bool isCompact = false;
		private string lastWarningSounded = "";
		private string lastBodyKey = null;
		private TlPalette pal;
		private FontFamily uiFont;
		private Grid chartGrid;
		private Border dashboardBorder;
		private Border headerBorder;
		private TextBlock headerTitle;
		private TextBlock statusText;
		private System.Windows.Shapes.Ellipse statusDot;
		private StackPanel bodyPanel;
		private TextBlock centerText;
		private Border dimOverlay;
		private DispatcherTimer uiTimer;
		private NinjaTrader.Gui.Chart.Chart chartWindow;

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Description									= @"Session discipline dashboard: counts your trades, win/loss streaks and realized P&L from the fills of the account selected in this chart's Chart Trader (each account tracked separately; Fallback Account is used only if Chart Trader's account can't be read), warns before a limit is hit, adds an optional cooldown after a loss and an optional trade-time window (optionally counting only trades opened inside it, so several charts can each run their own window).\n"
                            								+ "\nDeveloped by Istvan Cebrian | https://icpriceaction.com\r"
                         								   + "Support this free tool: https://buymeacoffee.com/icpriceaction";
				Name										= "icPA - Trade Limiter";
				Calculate									= Calculate.OnEachTick;
				IsOverlay									= true;
				DisplayInDataBox							= false;
				PaintPriceMarkers							= false;
				IsSuspendedWhileInactive					= false;
				BarsRequiredToPlot							= 0;	// no lookback; session detection must see the first bars

				// 1. General
				AccountName									= "Sim101";
				IgnoredAccounts								= "";
				ActiveLimitMode								= icPATL_LimitMode.Either;
				UseAccountWidePnl							= false;
				EnableTradeWindow							= false;
				StartTime									= DateTime.Parse("09:30", System.Globalization.CultureInfo.InvariantCulture);
				EndTime										= DateTime.Parse("12:00", System.Globalization.CultureInfo.InvariantCulture);
				WindowTimeZone								= icPATL_WindowTimeZone.USEastern;
				CountOnlyTradesInWindow						= false;
				DollarLimitsScope							= icPATL_DollarScope.PerWindow;

				// 2. Visuals
				ShowDashboardBox							= true;
				DashboardTheme								= icPATL_Theme.Dark;
				BoxLocation									= icPATL_BoxPosition.BottomLeft;
				StartCompact								= false;
				BoxColor									= FrozenHex("#D8DADC");
				FontColor									= FrozenHex("#111213");
				DashboardFontSize							= 12;
				BoxOpacity									= 92;
				DimChartOnLimit								= true;
				DimOpacity									= 60;

				// 3. Offsets & Thresholds
				MaxTotalTrades								= 5;
				MaxConsecutiveWins							= 3;
				MaxConsecutiveLosses						= 2;
				MaxDailyLoss								= 200;
				DailyProfitTarget							= 300;
				CooldownMinutes								= 0;

				// 4. Alerts
				WarnOneFromLimit							= true;
				WarnBeforeWinLimit							= false;
				WarnAtLossPercent							= 75;
				PlayWarningSound							= true;
			}
			else if (State == State.Configure)
			{
				// Brushes are used on the UI thread; freeze them so they can cross threads safely.
				BoxColor = FreezeBrush(BoxColor, FrozenHex("#D8DADC"));
				FontColor = FreezeBrush(FontColor, FrozenHex("#111213"));
				pal = TlPalette.Build(DashboardTheme, BoxColor, FontColor, BoxOpacity);
				windowTz = ResolveTimeZone(WindowTimeZone);
				isCompact = StartCompact;

				ignoredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				if (!string.IsNullOrEmpty(IgnoredAccounts))
				{
					foreach (string part in IgnoredAccounts.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
					{
						string name = part.Trim();
						if (name.Length > 0) ignoredNames.Add(name);
					}
				}
			}
			else if (State == State.DataLoaded)
			{
				// Start on the fallback account; the UI switches to Chart Trader's account once it is found
				fallbackAccount = null;
				lock (Account.All)
				{
					foreach (Account a in Account.All)
					{
						if (a.Name == AccountName)
						{
							fallbackAccount = a;
							break;
						}
					}
				}

				lock (accountLock)
				{
					myAccount = fallbackAccount;
					usingFallback = true;
					isIgnored = IsIgnoredAccount(fallbackAccount);
				}

				sessionIterator = new SessionIterator(Bars);

				// One-time prerequisite warnings (printed once per load, never per bar)
				if (fallbackAccount == null)
					Print(LogPrefix + "fallback account '" + AccountName + "' was not found. The account selected in Chart Trader is used once it can be read.");

				if (Calculate == Calculate.OnBarClose)
					Print(LogPrefix + "Calculate is set to 'On bar close'. Limits still work from fills, but Open P&L and the session reset only update when a bar closes. 'On each tick' is recommended.");
			}
			else if (State == State.Historical)
			{
				if (ChartControl != null)
				{
					uiDispatcher = ChartControl.Dispatcher;
					uiDispatcher.InvokeAsync(new Action(CreateWpfDashboard));
				}
			}
			else if (State == State.Realtime)
			{
				StartLiveTracking();
			}
			else if (State == State.Terminated)
			{
				// Stops account callbacks and the UI timer from acting after removal
				isTerminated = true;

				lock (accountLock)
				{
					if (subscribedAccount != null)
					{
						subscribedAccount.ExecutionUpdate -= OnAccountExecutionUpdate;
						subscribedAccount = null;
					}
				}

				Dispatcher d = ChartControl != null ? ChartControl.Dispatcher : uiDispatcher;
				if (d != null)
					d.InvokeAsync(new Action(DisposeWpfDashboard));
			}
		}

		protected override void OnBarUpdate()
		{
			if (CurrentBar < BarsRequiredToPlot) return;

			// Track the true session open (works for any timezone / session template).
			// IsFirstTickOfBar: run once per bar, not on every tick of the session's first bar.
			if (Bars.IsFirstBarOfSession && IsFirstTickOfBar && sessionIterator != null)
			{
				sessionIterator.GetNextSession(Time[0], true);
				DateTime begin = sessionIterator.ActualSessionBegin;

				if (begin != currentSessionStartTime)
				{
					bool live = State == State.Realtime;
					lock (stateLock)
					{
						currentSessionStartTime = begin;
						if (live) ResetSessionCountersLocked();
					}
					if (live) RequestUiRefresh();
				}
			}

			if (State == State.Realtime)
				lastPrice = Close[0];
		}

		// -------------------------------------------------------------
		// LIVE TRACKING STARTUP
		// -------------------------------------------------------------
		private void StartLiveTracking()
		{
			lock (accountLock)
			{
				isLive = true;
				StartTrackingLocked();
			}
		}

		// Subscribes to the current account and rebuilds today's state from its fills (accountLock held)
		private void StartTrackingLocked()
		{
			Account acct = myAccount;
			if (acct == null || isIgnored)
			{
				isReady = true;
				RequestUiRefresh();
				return;
			}

			// Subscribe first; any fill arriving during the rebuild is queued, not processed early.
			acct.ExecutionUpdate += OnAccountExecutionUpdate;
			subscribedAccount = acct;

			string master = Instrument.MasterInstrument.Name;
			List<Execution> snapshot;
			lock (acct.Executions)
			{
				// All of today's known fills for this instrument. Fills before the session open
				// only seed the position math (so a carried position closes correctly);
				// they are not counted as session trades. Runs once per account (stable time ordering).
				snapshot = acct.Executions
					.Where(e => e.Instrument != null && e.Instrument.MasterInstrument.Name == master)
					.OrderBy(e => e.Time)
					.ToList();
			}

			double accR, accU;
			ReadAccountPnl(out accR, out accU);

			lock (stateLock)
			{
				isRebuilding = true;

				foreach (Execution e in snapshot)
					ProcessExecutionLocked(e, accR, accU);

				foreach (Execution e in pendingLiveFills.OrderBy(x => x.Time))
					ProcessExecutionLocked(e, accR, accU);

				pendingLiveFills.Clear();
				isRebuilding = false;
				rebuildDone = true;

				EvaluateLimitsLocked(accR, accU);
			}

			isReady = true;
			RequestUiRefresh();
		}

		// Switches tracking to another account. Its counts are rebuilt from its own fills,
		// so every account keeps its own trades, streaks, P&L, cooldown and limits.
		private void ActivateAccount(Account account, bool fromChartTrader)
		{
			lock (accountLock)
			{
				if (isTerminated) return;

				bool accountChanged = !ReferenceEquals(account, myAccount);
				bool sourceChanged = usingFallback == fromChartTrader;
				if (!accountChanged && !sourceChanged) return;

				usingFallback = !fromChartTrader;

				if (account != null)
					Print(string.Format("{0}tracking account '{1}' ({2}){3}.", LogPrefix, AccountLabel(account),
						fromChartTrader ? "from Chart Trader" : "fallback: Chart Trader account not found",
						IsIgnoredAccount(account) ? " - ignored, no limits" : ""));

				if (!accountChanged)
				{
					RequestUiRefresh();	// only the "(fallback)" label changes
					return;
				}

				if (subscribedAccount != null)
				{
					subscribedAccount.ExecutionUpdate -= OnAccountExecutionUpdate;
					subscribedAccount = null;
				}

				isReady = false;
				lock (stateLock) { ResetAllLocked(); }

				myAccount = account;
				isIgnored = IsIgnoredAccount(account);

				if (isLive)
					StartTrackingLocked();
				else
					RequestUiRefresh();
			}
		}

		private bool IsIgnoredAccount(Account a)
		{
			if (a == null || ignoredNames == null || ignoredNames.Count == 0) return false;
			return ignoredNames.Contains(a.Name) || ignoredNames.Contains(AccountLabel(a));
		}

		// The account's display name (as shown in NinjaTrader) when the platform has one, else its name
		private static string AccountLabel(Account a)
		{
			if (a == null) return "";
			if (DisplayNameProp != null)
			{
				try
				{
					string dn = DisplayNameProp.GetValue(a, null) as string;
					if (!string.IsNullOrEmpty(dn)) return dn;
				}
				catch { }
			}
			return a.Name;
		}

		// -------------------------------------------------------------
		// ACCOUNT EVENTS (fire on a non-UI, non-NinjaScript thread)
		// -------------------------------------------------------------
		private void OnAccountExecutionUpdate(object sender, ExecutionEventArgs e)
		{
			if (isTerminated) return;

			Execution ex = e.Execution;
			if (ex == null || ex.Instrument == null) return;
			if (!ReferenceEquals(ex.Account, myAccount)) return;	// a fill from an account we just switched away from
			if (ex.Instrument.MasterInstrument.Name != Instrument.MasterInstrument.Name) return;

			double accR, accU;
			ReadAccountPnl(out accR, out accU);

			bool triggered;

			lock (stateLock)
			{
				if (!rebuildDone)
				{
					pendingLiveFills.Add(ex);
					return;
				}

				triggered = ProcessExecutionLocked(ex, accR, accU);
			}

			if (triggered)
				OnLimitTriggered();

			RequestUiRefresh();
		}

		// Window-only counting is on (needs the trade window enabled too)
		private bool WindowScoped
		{
			get { return EnableTradeWindow && CountOnlyTradesInWindow; }
		}

		// -------------------------------------------------------------
		// POSITION MATH (call with stateLock held)
		// Returns true if this fill newly triggered the limit (live only).
		// -------------------------------------------------------------
		private bool ProcessExecutionLocked(Execution ex, double accR, double accU)
		{
			if (string.IsNullOrEmpty(ex.ExecutionId)) return false;
			if (!processedExecutionIds.Add(ex.ExecutionId)) return false;

			int qty = ex.Quantity;
			if (qty <= 0) return false;

			bool isBuy = ex.MarketPosition == MarketPosition.Long;
			int signedQty = isBuy ? qty : -qty;
			double price = ex.Price;
			double commPerContract = ex.Commission / qty;
			double pointValue = ex.Instrument.MasterInstrument.PointValue;

			// Opening or adding to a position
			if (currentQty == 0 || Math.Sign(currentQty) == Math.Sign(signedQty))
			{
				if (currentQty == 0) posOpenTime = ex.Time;	// the trade belongs to the window it was opened in
				int absCur = Math.Abs(currentQty);
				avgPrice = absCur == 0 ? price : ((avgPrice * absCur) + (price * qty)) / (absCur + qty);
				currentQty += signedQty;
				posCommission += ex.Commission;
				return false;
			}

			// Reducing, closing or reversing
			int prevQty = currentQty;
			int closeQty = Math.Min(Math.Abs(prevQty), qty);
			double points = prevQty > 0 ? (price - avgPrice) : (avgPrice - price);

			posGrossPnl += points * closeQty * pointValue;
			posCommission += closeQty * commPerContract;
			currentQty += signedQty;

			// Partial close - position still open in the same direction
			if (currentQty != 0 && Math.Sign(currentQty) == Math.Sign(prevQty))
				return false;

			// Position flat or reversed: the round trip is complete
			double netTradePnl = posGrossPnl - posCommission;
			DateTime tradeOpenTime = posOpenTime;
			posGrossPnl = 0.0;

			int openQty = Math.Abs(currentQty);
			posCommission = openQty * commPerContract;
			avgPrice = openQty > 0 ? price : 0.0;
			posOpenTime = openQty > 0 ? ex.Time : DateTime.MinValue;

			// Only count trades that closed inside the current session
			if (ex.Time < currentSessionStartTime) return false;

			sessionNetPnlAll += netTradePnl;

			// Window-only counting: a trade opened outside this chart's window is not counted
			// and starts no cooldown. It can still matter for whole-session dollar limits.
			if (WindowScoped && !IsInWindowAt(tradeOpenTime))
				return EvaluateLimitsLocked(accR, accU);

			// A losing trade starts the cooldown
			if (netTradePnl < 0 && CooldownMinutes > 0)
			{
				DateTime until = ex.Time.AddMinutes(CooldownMinutes);
				if (until > cooldownUntil) cooldownUntil = until;
			}

			return RegisterClosedTradeLocked(netTradePnl, accR, accU);
		}

		private bool RegisterClosedTradeLocked(double netTradePnl, double accR, double accU)
		{
			totalTrades++;
			sessionNetPnl += netTradePnl;

			if (netTradePnl > 0)
			{
				consecWins++;
				consecLosses = 0;
			}
			else if (netTradePnl < 0)
			{
				consecLosses++;
				consecWins = 0;
			}
			else
			{
				consecWins = 0;
				consecLosses = 0;
			}

			return EvaluateLimitsLocked(accR, accU);
		}

		// Returns true only on the live transition into "limit reached".
		// The limit latches until the next session. Also computes the early-warning text.
		private bool EvaluateLimitsLocked(double accR, double accU)
		{
			// Per-window dollar limits use only counted (in-window) trades; whole-session uses all.
			double realized;
			if (UseAccountWidePnl)
				realized = accR;
			else if (WindowScoped && DollarLimitsScope == icPATL_DollarScope.WholeSession)
				realized = sessionNetPnlAll;
			else
				realized = sessionNetPnl;

			double unrealized;

			if (UseAccountWidePnl)
			{
				unrealized = accU;
			}
			else
			{
				unrealized = posGrossPnl - (currentQty != 0 ? posCommission : 0.0);
				if (currentQty != 0 && lastPrice > 0)
				{
					double pts = currentQty > 0 ? (lastPrice - avgPrice) : (avgPrice - lastPrice);
					unrealized += pts * Math.Abs(currentQty) * Instrument.MasterInstrument.PointValue;
				}
			}

			// Limits use realized (closed-trade) P&L only. Open P&L is display-only.
			double lossBasis = realized;

			displayRealized = realized;
			displayUnrealized = unrealized;
			displayLossUsed = Math.Max(0.0, -lossBasis);

			bool useQty = ActiveLimitMode != icPATL_LimitMode.Dollar;
			bool useDollar = ActiveLimitMode != icPATL_LimitMode.Quantity;

			bool hitQuantityLimit = (totalTrades >= MaxTotalTrades) ||
									(consecWins >= MaxConsecutiveWins) ||
									(consecLosses >= MaxConsecutiveLosses);

			bool hitDollarLimit = (lossBasis <= -MaxDailyLoss) ||
								  (realized >= DailyProfitTarget);

			bool hit = (useQty && hitQuantityLimit) || (useDollar && hitDollarLimit);

			// --- Early warning (most urgent first) ---
			string warning = "";
			if (!limitReached && !hit)
			{
				if (useDollar && WarnAtLossPercent > 0 && displayLossUsed >= MaxDailyLoss * WarnAtLossPercent / 100.0)
					warning = string.Format("{0:0}% of loss used", displayLossUsed / MaxDailyLoss * 100.0);
				else if (useQty && WarnOneFromLimit && MaxConsecutiveLosses > 1 && consecLosses == MaxConsecutiveLosses - 1)
					warning = "1 loss from limit";
				else if (useQty && WarnOneFromLimit && MaxTotalTrades > 1 && totalTrades == MaxTotalTrades - 1)
					warning = "Last trade";
				else if (useQty && WarnBeforeWinLimit && MaxConsecutiveWins > 1 && consecWins == MaxConsecutiveWins - 1)
					warning = "1 win from limit";
			}
			displayWarning = warning;

			if (hit && !limitReached)
			{
				limitReached = true;

				// Most serious reason first
				if (useDollar && lossBasis <= -MaxDailyLoss)						limitKind = LimitKind.MaxLoss;
				else if (useQty && consecLosses >= MaxConsecutiveLosses)			limitKind = LimitKind.LossStreak;
				else if (useDollar && realized >= DailyProfitTarget)				limitKind = LimitKind.ProfitTarget;
				else if (useQty && consecWins >= MaxConsecutiveWins)				limitKind = LimitKind.WinStreak;
				else																limitKind = LimitKind.MaxTrades;
				return !isRebuilding;
			}

			return false;
		}

		// Clears everything, including the open position, before tracking another account
		private void ResetAllLocked()
		{
			ResetSessionCountersLocked();
			currentQty = 0;
			avgPrice = 0.0;
			posGrossPnl = 0.0;
			posCommission = 0.0;
			posOpenTime = DateTime.MinValue;
			processedExecutionIds.Clear();
			pendingLiveFills.Clear();
			rebuildDone = false;
			displayRealized = 0.0;
			displayUnrealized = 0.0;
			displayLossUsed = 0.0;
		}

		private void ResetSessionCountersLocked()
		{
			// Open position (currentQty / avgPrice / commissions) deliberately carries over.
			totalTrades = 0;
			consecWins = 0;
			consecLosses = 0;
			sessionNetPnl = 0.0;
			sessionNetPnlAll = 0.0;
			limitReached = false;
			limitKind = LimitKind.None;
			cooldownUntil = DateTime.MinValue;
			displayWarning = "";
		}

		// -------------------------------------------------------------
		// ALERTS
		// -------------------------------------------------------------
		private void OnLimitTriggered()
		{
			// Alert only. Hitting the limit never closes a position you are already in.
			try { PlaySound(NinjaTrader.Core.Globals.InstallDir + @"\sounds\Alert2.wav"); }
			catch { }
		}

		// -------------------------------------------------------------
		// TRADE WINDOW & TIME ZONE
		// -------------------------------------------------------------
		private static TimeZoneInfo ResolveTimeZone(icPATL_WindowTimeZone zone)
		{
			string id = null;
			switch (zone)
			{
				case icPATL_WindowTimeZone.USEastern:		id = "Eastern Standard Time"; break;
				case icPATL_WindowTimeZone.USCentral:		id = "Central Standard Time"; break;
				case icPATL_WindowTimeZone.USPacific:		id = "Pacific Standard Time"; break;
				case icPATL_WindowTimeZone.London:			id = "GMT Standard Time"; break;
				case icPATL_WindowTimeZone.CentralEurope:	id = "W. Europe Standard Time"; break;
				case icPATL_WindowTimeZone.Tokyo:			id = "Tokyo Standard Time"; break;
				case icPATL_WindowTimeZone.Sydney:			id = "AUS Eastern Standard Time"; break;
				default:									return null; // NinjaTrader's own setting
			}

			try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
			catch { return null; }
		}

		private string TimeZoneLabel()
		{
			switch (WindowTimeZone)
			{
				case icPATL_WindowTimeZone.USEastern:		return "ET";
				case icPATL_WindowTimeZone.USCentral:		return "CT";
				case icPATL_WindowTimeZone.USPacific:		return "PT";
				case icPATL_WindowTimeZone.London:			return "UK";
				case icPATL_WindowTimeZone.CentralEurope:	return "CET";
				case icPATL_WindowTimeZone.Tokyo:			return "JST";
				case icPATL_WindowTimeZone.Sydney:			return "AET";
				default:									return "";
			}
		}

		// Platform "now" in NinjaTrader's time zone. Uses the Playback clock when
		// connected to Playback, so the trade window follows the replayed market time.
		private static DateTime PlatformNow()
		{
			try
			{
				Connection playback = Connection.PlaybackConnection;
				if (playback != null)
					return playback.Now;
			}
			catch { }

			return NinjaTrader.Core.Globals.Now;
		}

		// Current time expressed in the trade window's time zone
		private DateTime GetWindowNow()
		{
			return ToWindowTime(PlatformNow());
		}

		// Converts a platform time (NinjaTrader's time zone, e.g. an execution time) to the window time zone
		private DateTime ToWindowTime(DateTime platformTime)
		{
			if (windowTz == null) return platformTime;

			try
			{
				TimeZoneInfo source = NinjaTrader.Core.Globals.GeneralOptions.TimeZoneInfo;
				return TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(platformTime, DateTimeKind.Unspecified), source, windowTz);
			}
			catch
			{
				return platformTime;
			}
		}

		// Was this platform time inside the trade window?
		private bool IsInWindowAt(DateTime platformTime)
		{
			if (!EnableTradeWindow) return true;
			if (platformTime == DateTime.MinValue) return false;
			TimeSpan unused;
			return !IsOutsideWindow(ToWindowTime(platformTime), out unused);
		}

		private static string FormatClock(TimeSpan t)
		{
			int secs = Math.Max(0, (int)Math.Ceiling(t.TotalSeconds));
			return string.Format("{0}:{1:00}", secs / 60, secs % 60);
		}

		private bool IsOutsideWindow(DateTime currentTime, out TimeSpan timeUntilStart)
		{
			TimeSpan now = currentTime.TimeOfDay;
			TimeSpan start = StartTime.TimeOfDay;
			TimeSpan end = EndTime.TimeOfDay;
			bool outside;

			if (start < end)
				outside = (now < start || now >= end);
			else
				outside = (now >= end && now < start);

			if (now <= start)
				timeUntilStart = start - now;
			else
				timeUntilStart = (TimeSpan.FromHours(24) - now) + start;

			return outside;
		}

		// -------------------------------------------------------------
		// HELPERS
		// -------------------------------------------------------------
		private void ReadAccountPnl(out double realized, out double unrealized)
		{
			realized = 0.0;
			unrealized = 0.0;

			// Read outside stateLock to avoid lock-ordering issues with NinjaTrader's internals
			Account acct = myAccount;	// read once: the tracked account can change on the UI thread
			if (UseAccountWidePnl && acct != null)
			{
				realized = acct.Get(AccountItem.RealizedProfitLoss, Currency.UsDollar);
				unrealized = acct.Get(AccountItem.UnrealizedProfitLoss, Currency.UsDollar);
			}
		}

		private static string FormatMoney(double amount)
		{
			return amount < 0 ? string.Format("\u2212${0:N2}", Math.Abs(amount)) : string.Format("${0:N2}", amount);
		}

		private static string FormatMoneyShort(double amount)
		{
			return string.Format("${0:N0}", Math.Abs(amount));
		}

		private static string FormatSpan(TimeSpan t)
		{
			if (t.TotalHours >= 1) return string.Format("{0}h {1}m", (int)t.TotalHours, t.Minutes);
			return string.Format("{0}m", Math.Max(1, (int)Math.Ceiling(t.TotalMinutes)));
		}

		private static Brush FrozenHex(string hex)
		{
			SolidColorBrush b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
			b.Freeze();
			return b;
		}

		private static Brush FreezeBrush(Brush brush, Brush fallback)
		{
			Brush b = brush ?? fallback;
			if (b.IsFrozen) return b;
			Brush clone = b.Clone();
			clone.Freeze();
			return clone;
		}

		// Set of IDs with a fixed capacity: the oldest IDs are dropped first, so long-running
		// charts never grow these collections without limit.
		private sealed class BoundedIdSet
		{
			private readonly HashSet<string> set = new HashSet<string>();
			private readonly Queue<string> order = new Queue<string>();
			private readonly int capacity;

			public BoundedIdSet(int capacity)
			{
				this.capacity = Math.Max(1, capacity);
			}

			public bool Add(string id)
			{
				if (id == null || !set.Add(id)) return false;
				order.Enqueue(id);
				while (order.Count > capacity)
					set.Remove(order.Dequeue());
				return true;
			}

			public void Clear()
			{
				set.Clear();
				order.Clear();
			}
		}

		// -------------------------------------------------------------
		// THEME PALETTE (all brushes frozen; safe on any thread)
		// -------------------------------------------------------------
		private class TlPalette
		{
			public Brush Background, Border, Divider, Track;
			public Brush Text, Strong, Muted;
			public Brush Accent, Positive, Negative, Warning, Danger, HeaderDanger, HeaderPositive, HeaderNeutral;

			private static Brush Hex(string hex, double opacity)
			{
				SolidColorBrush b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
				b.Opacity = opacity;
				b.Freeze();
				return b;
			}

			private static Brush Hex(string hex) { return Hex(hex, 1.0); }

			private static TlPalette Dark(double bgOpacity)
			{
				TlPalette p = new TlPalette();
				p.Background	= Hex("#1C202A", bgOpacity);
				p.Border		= Hex("#2E3445");
				p.Divider		= Hex("#2E3445");
				p.Track			= Hex("#2E3445");
				p.Text			= Hex("#C9CED8");
				p.Strong		= Hex("#E6E9EF");
				p.Muted			= Hex("#7D8597");
				p.Accent		= Hex("#5B8DEF");
				p.Positive		= Hex("#4CC38A");
				p.Negative		= Hex("#F0807A");
				p.Warning		= Hex("#EF9F27");
				p.Danger		= Hex("#E24B4A");
				p.HeaderDanger	= Hex("#5A1E1E");
				p.HeaderPositive= Hex("#173D2C");
				p.HeaderNeutral	= Hex("#1E2A4A");
				return p;
			}

			private static TlPalette Light(double bgOpacity)
			{
				TlPalette p = new TlPalette();
				p.Background	= Hex("#FFFFFF", bgOpacity);
				p.Border		= Hex("#D0D5DD");
				p.Divider		= Hex("#E4E7EC");
				p.Track			= Hex("#E4E7EC");
				p.Text			= Hex("#344054");
				p.Strong		= Hex("#101828");
				p.Muted			= Hex("#667085");
				p.Accent		= Hex("#2F6FDB");
				p.Positive		= Hex("#1A7F37");
				p.Negative		= Hex("#C4320A");
				p.Warning		= Hex("#B54708");
				p.Danger		= Hex("#D92D20");
				p.HeaderDanger	= Hex("#FEE4E2");
				p.HeaderPositive= Hex("#DCFAE6");
				p.HeaderNeutral	= Hex("#E0EAFF");
				return p;
			}

			public static TlPalette Build(icPATL_Theme theme, Brush customBg, Brush customText, int opacityPercent)
			{
				double op = Math.Max(0, Math.Min(100, opacityPercent)) / 100.0;

				if (theme == icPATL_Theme.Light) return Light(op);
				if (theme == icPATL_Theme.Dark) return Dark(op);

				// Custom: pick dark/light accents based on the background's brightness
				bool darkBg = true;
				SolidColorBrush sb = customBg as SolidColorBrush;
				if (sb != null)
					darkBg = (0.299 * sb.Color.R + 0.587 * sb.Color.G + 0.114 * sb.Color.B) / 255.0 < 0.5;

				TlPalette p = darkBg ? Dark(op) : Light(op);

				if (customBg != null)
				{
					Brush bg = customBg.Clone();
					bg.Opacity = op;
					bg.Freeze();
					p.Background = bg;
				}

				if (customText != null)
				{
					p.Text = customText;
					p.Strong = customText;

					SolidColorBrush st = customText as SolidColorBrush;
					if (st != null)
					{
						SolidColorBrush muted = new SolidColorBrush(st.Color);
						muted.Opacity = 0.65;
						muted.Freeze();
						p.Muted = muted;
					}
				}

				return p;
			}
		}

		// -------------------------------------------------------------
		// NATIVE WPF DASHBOARD (all methods below run on the UI thread)
		// -------------------------------------------------------------
		private void RequestUiRefresh()
		{
			if (isTerminated) return;
			ChartControl cc = ChartControl;
			if (cc != null)
				cc.Dispatcher.InvokeAsync(new Action(RefreshUi));
		}

		private void CreateWpfDashboard()
		{
			if (isTerminated || ChartControl == null) return;

			DisposeWpfDashboard();

			chartGrid = ChartControl.Parent as Grid;
			if (chartGrid == null) return;

			if (pal == null) pal = TlPalette.Build(DashboardTheme, BoxColor, FontColor, BoxOpacity);
			uiFont = new FontFamily("Segoe UI");
			lastBodyKey = null;

			// Header: title on the left, status dot + text on the right. Click to collapse.
			headerTitle = MakeText("", pal.Strong, FontWeights.Medium, DashboardFontSize + 0.5);

			statusDot = new System.Windows.Shapes.Ellipse
			{
				Width = 7,
				Height = 7,
				Margin = new Thickness(0, 0, 5, 0),
				VerticalAlignment = VerticalAlignment.Center
			};
			statusText = MakeText("", pal.Muted, FontWeights.Normal, DashboardFontSize - 1);
			statusText.VerticalAlignment = VerticalAlignment.Center;

			StackPanel statusPanel = new StackPanel
			{
				Orientation = System.Windows.Controls.Orientation.Horizontal,
				HorizontalAlignment = HorizontalAlignment.Right,
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(10, 0, 0, 0)
			};
			statusPanel.Children.Add(statusDot);
			statusPanel.Children.Add(statusText);

			Grid headerGrid = new Grid();
			headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
			Grid.SetColumn(statusPanel, 1);
			headerGrid.Children.Add(headerTitle);
			headerGrid.Children.Add(statusPanel);

			headerBorder = new Border
			{
				Background = Brushes.Transparent,
				Padding = new Thickness(10, 7, 10, 7),
				Cursor = System.Windows.Input.Cursors.Hand,
				ToolTip = "Click to collapse or expand",
				Child = headerGrid
			};
			headerBorder.MouseLeftButtonDown += OnHeaderMouseDown;

			bodyPanel = new StackPanel { IsHitTestVisible = false };

			StackPanel outer = new StackPanel();
			outer.Children.Add(headerBorder);
			outer.Children.Add(bodyPanel);

			dashboardBorder = new Border
			{
				Background = pal.Background,
				BorderBrush = pal.Border,
				BorderThickness = new Thickness(1),
				CornerRadius = new CornerRadius(6),
				Width = DashboardWidth(),
				SnapsToDevicePixels = true,
				Child = outer
			};
			TextOptions.SetTextFormattingMode(dashboardBorder, TextFormattingMode.Display);

			centerText = new TextBlock
			{
				FontFamily = uiFont,
				FontWeight = FontWeights.SemiBold,
				TextAlignment = TextAlignment.Center,
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center,
				IsHitTestVisible = false,
				Visibility = Visibility.Collapsed
			};

			// Dark "filter screen" over the chart area, shown with the on-chart stop messages.
			// Clicks pass through, so the chart stays usable underneath.
			SolidColorBrush dimBrush = new SolidColorBrush(Colors.Black);
			dimBrush.Opacity = Math.Max(10, Math.Min(95, DimOpacity)) / 100.0;
			dimBrush.Freeze();
			dimOverlay = new Border
			{
				Background = dimBrush,
				IsHitTestVisible = false,
				Visibility = Visibility.Collapsed
			};
			Grid.SetRow(dimOverlay, Grid.GetRow(ChartControl));
			Grid.SetColumn(dimOverlay, Grid.GetColumn(ChartControl));
			Grid.SetRowSpan(dimOverlay, Grid.GetRowSpan(ChartControl));
			Grid.SetColumnSpan(dimOverlay, Grid.GetColumnSpan(ChartControl));

			// The dashboard shares the chart's grid cell, so its offsets are measured from the chart itself
			Grid.SetRow(dashboardBorder, Grid.GetRow(ChartControl));
			Grid.SetColumn(dashboardBorder, Grid.GetColumn(ChartControl));
			Grid.SetRowSpan(dashboardBorder, Grid.GetRowSpan(ChartControl));
			Grid.SetColumnSpan(dashboardBorder, Grid.GetColumnSpan(ChartControl));

			ApplyDashboardAlignment();
			chartGrid.Children.Add(dimOverlay);			// bottom: dims the chart
			chartGrid.Children.Add(centerText);			// message on top of the dim
			chartGrid.Children.Add(dashboardBorder);	// dashboard stays bright on top

			// Hide the overlay when this chart's tab isn't the selected one
			chartWindow = Window.GetWindow(ChartControl.Parent) as NinjaTrader.Gui.Chart.Chart;
			if (chartWindow != null && chartWindow.MainTabControl != null)
				chartWindow.MainTabControl.SelectionChanged += OnTabSelectionChanged;

			// Wall-clock refresh: countdown and window logic work even with no ticks
			uiTimer = new DispatcherTimer(DispatcherPriority.Background, ChartControl.Dispatcher);
			uiTimer.Interval = TimeSpan.FromSeconds(1);
			uiTimer.Tick += OnUiTimerTick;
			uiTimer.Start();

			SyncChartTraderAccount();
			RefreshUi();
		}

		private void DisposeWpfDashboard()
		{
			if (uiTimer != null)
			{
				uiTimer.Stop();
				uiTimer.Tick -= OnUiTimerTick;
				uiTimer = null;
			}

			if (chartWindow != null && chartWindow.MainTabControl != null)
				chartWindow.MainTabControl.SelectionChanged -= OnTabSelectionChanged;
			chartWindow = null;

			if (headerBorder != null)
				headerBorder.MouseLeftButtonDown -= OnHeaderMouseDown;

			if (chartGrid != null)
			{
				if (dashboardBorder != null) chartGrid.Children.Remove(dashboardBorder);
				if (centerText != null) chartGrid.Children.Remove(centerText);
				if (dimOverlay != null) chartGrid.Children.Remove(dimOverlay);
			}

			chartGrid = null;
			dimOverlay = null;
			dashboardBorder = null;
			headerBorder = null;
			headerTitle = null;
			statusText = null;
			statusDot = null;
			bodyPanel = null;
			centerText = null;
			lastBodyKey = null;
		}

		private void OnUiTimerTick(object sender, EventArgs e)
		{
			// Safety net: if the terminate-time cleanup could not reach this chart, stop here
			if (isTerminated)
			{
				DisposeWpfDashboard();
				return;
			}

			SyncChartTraderAccount();
			RefreshUi();
		}

		// Follows the account selected in Chart Trader; falls back to the Fallback Account setting
		private void SyncChartTraderAccount()
		{
			if (isTerminated) return;

			bool selectorFound;
			Account ct = ReadChartTraderAccount(out selectorFound);

			if (selectorFound && ct == null) return;	// selector exists but has no account yet: keep the current one

			if (ct != null)
				ActivateAccount(ct, true);
			else
				ActivateAccount(fallbackAccount, false);
		}

		private Account ReadChartTraderAccount(out bool selectorFound)
		{
			selectorFound = false;
			try
			{
				// Once found, the selector is kept (it stays alive while its tab is hidden)
				if (chartTraderSelector == null && DateTime.UtcNow >= nextSelectorSearch)
				{
					chartTraderSelector = FindChartTraderSelector();
					nextSelectorSearch = DateTime.UtcNow.AddSeconds(5);	// limits tree searches while Chart Trader is missing
				}

				if (chartTraderSelector == null) return null;
				selectorFound = true;
				return chartTraderSelector.SelectedAccount;
			}
			catch
			{
				chartTraderSelector = null;
				return null;
			}
		}

		// NinjaTrader has no official API for Chart Trader's account; find its account selector in this
		// chart window, preferring the one inside this chart's own tab.
		private NinjaTrader.Gui.Tools.AccountSelector FindChartTraderSelector()
		{
			if (ChartControl == null) return null;
			Window window = Window.GetWindow(ChartControl);
			if (window == null) return null;

			ChartTab myTab = null;
			DependencyObject node = ChartControl;
			while (node != null && myTab == null)
			{
				myTab = node as ChartTab;
				node = VisualTreeHelper.GetParent(node);
			}

			NinjaTrader.Gui.Tools.AccountSelector named = null, namedInTab = null, any = null;
			Stack<DependencyObject> stack = new Stack<DependencyObject>();
			stack.Push(window);
			int visited = 0;

			while (stack.Count > 0 && visited < 50000)
			{
				DependencyObject d = stack.Pop();
				visited++;

				NinjaTrader.Gui.Tools.AccountSelector sel = d as NinjaTrader.Gui.Tools.AccountSelector;
				if (sel != null)
				{
					if (sel.Name == "ChartTraderControlAccountSelector")
					{
						if (named == null) named = sel;
						if (myTab != null && namedInTab == null && IsDescendantOf(sel, myTab)) namedInTab = sel;
					}
					else if (any == null)
					{
						any = sel;
					}
				}

				int count = VisualTreeHelper.GetChildrenCount(d);
				for (int i = 0; i < count; i++)
					stack.Push(VisualTreeHelper.GetChild(d, i));
			}

			return namedInTab ?? named ?? any;
		}

		private static bool IsDescendantOf(DependencyObject child, DependencyObject ancestor)
		{
			DependencyObject d = child;
			while (d != null)
			{
				if (ReferenceEquals(d, ancestor)) return true;
				d = VisualTreeHelper.GetParent(d);
			}
			return false;
		}

		private void OnTabSelectionChanged(object sender, SelectionChangedEventArgs e)
		{
			RefreshUi();
		}

		private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
		{
			isCompact = !isCompact;
			e.Handled = true;
			RefreshUi();
		}

		private bool IsChartTabSelected()
		{
			try
			{
				if (chartWindow == null || chartWindow.MainTabControl == null) return true;
				TabItem selected = chartWindow.MainTabControl.SelectedItem as TabItem;
				if (selected == null) return true;
				ChartTab tab = selected.Content as ChartTab;
				return tab == null || tab.ChartControl == ChartControl;
			}
			catch
			{
				return true;
			}
		}

		private double DashboardWidth()
		{
			return Math.Max(210.0, DashboardFontSize * 19.0);
		}

		// Gap between the dashboard and the bottom edge of the price panel (above the time axis)
		private const double BottomGap = 30.0;

		private void ApplyDashboardAlignment()
		{
			if (dashboardBorder == null) return;

			double bottom = PricePanelBottomInset() + BottomGap;

			switch (BoxLocation)
			{
				case icPATL_BoxPosition.TopLeft:
					dashboardBorder.HorizontalAlignment = HorizontalAlignment.Left;
					dashboardBorder.VerticalAlignment = VerticalAlignment.Top;
					dashboardBorder.Margin = new Thickness(10, 10, 0, 0);
					break;
				case icPATL_BoxPosition.TopCenter:
					dashboardBorder.HorizontalAlignment = HorizontalAlignment.Center;
					dashboardBorder.VerticalAlignment = VerticalAlignment.Top;
					dashboardBorder.Margin = new Thickness(0, 10, 0, 0);
					break;
				case icPATL_BoxPosition.TopRight:
					dashboardBorder.HorizontalAlignment = HorizontalAlignment.Right;
					dashboardBorder.VerticalAlignment = VerticalAlignment.Top;
					dashboardBorder.Margin = new Thickness(0, 10, 55, 0);
					break;
				case icPATL_BoxPosition.BottomLeft:
					dashboardBorder.HorizontalAlignment = HorizontalAlignment.Left;
					dashboardBorder.VerticalAlignment = VerticalAlignment.Bottom;
					dashboardBorder.Margin = new Thickness(10, 0, 0, bottom);
					break;
				case icPATL_BoxPosition.BottomCenter:
					dashboardBorder.HorizontalAlignment = HorizontalAlignment.Center;
					dashboardBorder.VerticalAlignment = VerticalAlignment.Bottom;
					dashboardBorder.Margin = new Thickness(0, 0, 0, bottom);
					break;
				case icPATL_BoxPosition.BottomRight:
					dashboardBorder.HorizontalAlignment = HorizontalAlignment.Right;
					dashboardBorder.VerticalAlignment = VerticalAlignment.Bottom;
					dashboardBorder.Margin = new Thickness(0, 0, 55, bottom);
					break;
			}
		}

		// Height of the area below the bottom price panel (the time axis), in WPF units.
		// Anchoring to the panel keeps the dashboard aligned with toolbars drawn inside the
		// price panel, whatever the axis font size or Windows display scaling.
		private double PricePanelBottomInset()
		{
			try
			{
				if (ChartControl == null || ChartControl.ChartPanels == null || ChartControl.ChartPanels.Count == 0)
					return 0;

				ChartPanel last = ChartControl.ChartPanels[ChartControl.ChartPanels.Count - 1];
				double controlHeight = ChartControl.ActualHeight;
				double panelBottom = -1;

				// Preferred: ask WPF where the panel ends, if the panel is a WPF element
				FrameworkElement fe = ((object)last) as FrameworkElement;
				if (fe != null && fe.ActualHeight > 0)
				{
					try { panelBottom = fe.TranslatePoint(new Point(0, fe.ActualHeight), ChartControl).Y; }
					catch { panelBottom = -1; }
				}

				// Fallback: the panel's own coordinates (device pixels), converted to WPF units
				if (panelBottom < 0)
				{
					double scale = 1.0;
					PresentationSource src = PresentationSource.FromVisual(ChartControl);
					if (src != null && src.CompositionTarget != null && src.CompositionTarget.TransformToDevice.M22 > 0)
						scale = src.CompositionTarget.TransformToDevice.M22;
					panelBottom = (last.Y + last.H) / scale;
				}

				double inset = controlHeight - panelBottom;
				return (inset > 0 && inset < controlHeight / 2) ? inset : 0;
			}
			catch
			{
				return 0;
			}
		}

		// --- Small WPF builders ---
		private TextBlock MakeText(string text, Brush fg, FontWeight weight, double size)
		{
			return new TextBlock
			{
				Text = text,
				Foreground = fg,
				FontWeight = weight,
				FontSize = size,
				FontFamily = uiFont,
				TextTrimming = TextTrimming.CharacterEllipsis
			};
		}

		private StackPanel MakeSection(string title)
		{
			StackPanel s = new StackPanel { Margin = new Thickness(10, 7, 10, 7) };
			TextBlock t = MakeText(title, pal.Muted, FontWeights.Normal, DashboardFontSize - 1);
			t.Margin = new Thickness(0, 0, 0, 3);
			s.Children.Add(t);
			return s;
		}

		private UIElement MakeDivider()
		{
			return new Border { Height = 1, Background = pal.Divider, SnapsToDevicePixels = true };
		}

		private UIElement MakeRow(string label, string value, Brush labelBrush, Brush valueBrush, double size, FontWeight valueWeight)
		{
			Grid g = new Grid { Margin = new Thickness(0, 1, 0, 1) };
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

			TextBlock l = MakeText(label, labelBrush, FontWeights.Normal, size);
			TextBlock v = MakeText(value, valueBrush, valueWeight, size);
			v.HorizontalAlignment = HorizontalAlignment.Right;
			v.Margin = new Thickness(12, 0, 0, 0);
			Grid.SetColumn(v, 1);

			g.Children.Add(l);
			g.Children.Add(v);
			return g;
		}

		private UIElement MakeRow(string label, string value, Brush valueBrush)
		{
			return MakeRow(label, value, pal.Text, valueBrush, DashboardFontSize, FontWeights.Medium);
		}

		private UIElement MakeCaption(string label, string value)
		{
			UIElement row = MakeRow(label, value, pal.Muted, pal.Muted, DashboardFontSize - 1, FontWeights.Normal);
			((FrameworkElement)row).Margin = new Thickness(0, 5, 0, 0);
			return row;
		}

		private UIElement MakeBar(double fraction, Brush fill)
		{
			double f = Math.Max(0.0, Math.Min(1.0, fraction));

			Grid g = new Grid { Height = 3, Margin = new Thickness(0, 3, 0, 3) };
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(f, GridUnitType.Star) });
			g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0 - f, GridUnitType.Star) });

			Border track = new Border { Background = pal.Track, CornerRadius = new CornerRadius(1.5) };
			Grid.SetColumnSpan(track, 2);
			Border bar = new Border { Background = fill, CornerRadius = new CornerRadius(1.5) };

			g.Children.Add(track);
			if (f > 0) g.Children.Add(bar);
			return g;
		}

		private Brush CountBrush(int value, int max)
		{
			if (value >= max) return pal.Danger;
			if (max > 1 && value == max - 1) return pal.Warning;
			return pal.Strong;
		}

		private Brush PnlBrush(double value)
		{
			if (value > 0.005) return pal.Positive;
			if (value < -0.005) return pal.Negative;
			return pal.Strong;
		}

		private string HeaderTitle()
		{
			return Instrument.MasterInstrument.Name + " \u00B7 " + AccountLabel(myAccount) + (usingFallback ? " (fallback)" : "");
		}

		private void SetHeader(string title, string status, Brush dotBrush, Brush statusBrush, Brush headerBg)
		{
			headerTitle.Text = title;
			statusText.Text = status;
			statusText.Foreground = statusBrush;
			statusDot.Fill = dotBrush;
			headerBorder.Background = headerBg;
		}

		// -------------------------------------------------------------
		// MAIN UI REFRESH
		// -------------------------------------------------------------
		private void RefreshUi()
		{
			if (isTerminated) return;
			if (dashboardBorder == null || bodyPanel == null || centerText == null) return;

			bool tabSelected = IsChartTabSelected();
			dashboardBorder.Visibility = (ShowDashboardBox && tabSelected) ? Visibility.Visible : Visibility.Collapsed;
			dashboardBorder.Width = DashboardWidth();
			ApplyDashboardAlignment();
			if (dimOverlay != null) dimOverlay.Visibility = Visibility.Collapsed;

			headerTitle.Foreground = pal.Strong;

			// --- No account (Chart Trader not found and fallback not found) ---
			if (myAccount == null)
			{
				SetHeader(Instrument.MasterInstrument.Name + " \u00B7 no account", "Check fallback", pal.Danger, pal.Danger, pal.HeaderDanger);
				bodyPanel.Children.Clear();
				lastBodyKey = null;
				centerText.Visibility = Visibility.Collapsed;
				return;
			}

			// --- Ignored account: header only, greyed out ---
			if (isIgnored)
			{
				SetHeader(HeaderTitle(), "Ignored, no limits", pal.Muted, pal.Muted, Brushes.Transparent);
				headerTitle.Foreground = pal.Muted;
				bodyPanel.Children.Clear();
				bodyPanel.Visibility = Visibility.Collapsed;
				lastBodyKey = null;
				lastWarningSounded = "";
				centerText.Visibility = Visibility.Collapsed;
				return;
			}

			// --- Still loading ---
			if (!isReady)
			{
				SetHeader(HeaderTitle(), "Loading\u2026", pal.Muted, pal.Muted, Brushes.Transparent);
				bodyPanel.Children.Clear();
				lastBodyKey = null;
				centerText.Visibility = Visibility.Collapsed;
				return;
			}

			// --- Re-evaluate (picks up unrealized P&L moves and late account P&L updates) ---
			double accR, accU;
			ReadAccountPnl(out accR, out accU);

			bool triggered, limit;
			LimitKind kind;
			DateTime coolUntil;
			int trades, wins, losses;
			double realized, unrealized, lossUsed;
			string warning;

			lock (stateLock)
			{
				triggered = EvaluateLimitsLocked(accR, accU);
				limit = limitReached;
				kind = limitKind;
				coolUntil = cooldownUntil;
				trades = totalTrades;
				wins = consecWins;
				losses = consecLosses;
				realized = displayRealized;
				unrealized = displayUnrealized;
				lossUsed = displayLossUsed;
				warning = displayWarning;
			}

			if (triggered) OnLimitTriggered();

			// --- Trade window ---
			TimeSpan timeUntilStart = TimeSpan.Zero;
			bool outsideWindow = EnableTradeWindow && IsOutsideWindow(GetWindowNow(), out timeUntilStart);
			string tz = TimeZoneLabel();
			string tzSuffix = tz.Length > 0 ? " " + tz : "";

			// --- Cooldown after a loss ---
			TimeSpan coolLeft = coolUntil - PlatformNow();
			bool inCooldown = CooldownMinutes > 0 && coolLeft > TimeSpan.Zero;
			string coolClock = inCooldown ? FormatClock(coolLeft) : "";

			// --- Early-warning sound (once per new warning) ---
			if (!limit && warning.Length > 0 && warning != lastWarningSounded)
			{
				// Only re-sound when the type of warning changes, not as the % ticks up
				string warningKey = warning.Contains("%") ? "loss%" : warning;
				if (warningKey != lastWarningSounded)
				{
					if (PlayWarningSound)
					{
						try { PlaySound(NinjaTrader.Core.Globals.InstallDir + @"\sounds\Alert1.wav"); }
						catch { }
					}
					lastWarningSounded = warningKey;
				}
			}
			else if (warning.Length == 0)
			{
				lastWarningSounded = "";
			}

			// With window-only counting, once this chart's window is closed it shows "Window closed"
			// instead of a limit or cooldown message (counters stay frozen until the next session).
			bool scoped = WindowScoped;
			bool scopedClosed = scoped && outsideWindow;

			// --- Header / status ---
			if (scopedClosed)
			{
				SetHeader(HeaderTitle(), limit ? "Window closed \u00B7 limit hit" : "Window closed", pal.Muted, pal.Muted, Brushes.Transparent);
			}
			else if (limit)
			{
				if (kind == LimitKind.ProfitTarget)
					SetHeader(HeaderTitle(), "Target reached", pal.Positive, pal.Positive, pal.HeaderPositive);
				else if (kind == LimitKind.WinStreak)
					SetHeader(HeaderTitle(), "Win streak limit", pal.Positive, pal.Positive, pal.HeaderPositive);
				else if (kind == LimitKind.MaxTrades)
					SetHeader(HeaderTitle(), "Trade limit reached", pal.Accent, pal.Accent, pal.HeaderNeutral);
				else
					SetHeader(HeaderTitle(), "Stop trading", pal.Danger, pal.Danger, pal.HeaderDanger);
			}
			else if (inCooldown)
				SetHeader(HeaderTitle(), "Cooldown " + coolClock, pal.Accent, pal.Accent, pal.HeaderNeutral);
			else if (outsideWindow)
				SetHeader(HeaderTitle(), "Window closed", pal.Muted, pal.Muted, Brushes.Transparent);
			else if (warning.Length > 0)
				SetHeader(HeaderTitle(), warning, pal.Warning, pal.Warning, Brushes.Transparent);
			else
				SetHeader(HeaderTitle(), "Active", pal.Positive, pal.Text, Brushes.Transparent);

			// --- Footer info (computed first so it is part of the change check) ---
			string windowInfo;
			if (!EnableTradeWindow)
				windowInfo = "Off";
			else if (outsideWindow)
				windowInfo = "Opens in " + FormatSpan(timeUntilStart);
			else
				windowInfo = "Open until " + EndTime.ToString("HH:mm") + tzSuffix;

			bool dollarPerWindow = scoped && !UseAccountWidePnl && DollarLimitsScope == icPATL_DollarScope.PerWindow;

			// --- Body (rebuilt only when a displayed value changes) ---
			bodyPanel.Visibility = isCompact ? Visibility.Collapsed : Visibility.Visible;

			if (!isCompact)
			{
				string bodyKey = string.Concat(
					trades.ToString(), "|", wins.ToString(), "|", losses.ToString(), "|",
					FormatMoney(realized), "|", FormatMoney(unrealized), "|", FormatMoney(lossUsed), "|",
					windowInfo);

				if (bodyKey != lastBodyKey)
				{
					lastBodyKey = bodyKey;
					bodyPanel.Children.Clear();

					if (ActiveLimitMode != icPATL_LimitMode.Dollar)
					{
						bodyPanel.Children.Add(MakeDivider());
						StackPanel s = MakeSection(scoped ? "Trades in window" : "Trades");
						Brush takenBrush = CountBrush(trades, MaxTotalTrades);
						s.Children.Add(MakeRow("Taken", trades + " / " + MaxTotalTrades, takenBrush));
						s.Children.Add(MakeBar((double)trades / MaxTotalTrades, takenBrush == pal.Strong ? pal.Accent : takenBrush));
						// Win streak only turns amber one-from-limit when that warning is enabled
						Brush winBrush = (!WarnBeforeWinLimit && wins < MaxConsecutiveWins) ? pal.Strong : CountBrush(wins, MaxConsecutiveWins);
						s.Children.Add(MakeRow("Win streak", wins + " / " + MaxConsecutiveWins, winBrush));
						s.Children.Add(MakeRow("Loss streak", losses + " / " + MaxConsecutiveLosses, CountBrush(losses, MaxConsecutiveLosses)));
						bodyPanel.Children.Add(s);
					}

					if (ActiveLimitMode != icPATL_LimitMode.Quantity)
					{
						bodyPanel.Children.Add(MakeDivider());
						StackPanel s = MakeSection(dollarPerWindow ? "P&L in window" : "P&L");
						string realizedLabel = UseAccountWidePnl ? "Account realized" : (scoped && !dollarPerWindow ? "Session realized" : "Realized");
						s.Children.Add(MakeRow(realizedLabel, FormatMoney(realized), PnlBrush(realized)));
						// Open P&L is informational. Amber if closing now would breach the max daily loss.
						Brush openBrush = (unrealized < 0 && realized + unrealized <= -MaxDailyLoss) ? pal.Warning : PnlBrush(unrealized);
						s.Children.Add(MakeRow("Open", FormatMoney(unrealized), openBrush));

						double lossFrac = lossUsed / MaxDailyLoss;
						Brush lossBrush = lossFrac >= 1.0 ? pal.Danger
							: (WarnAtLossPercent > 0 && lossFrac * 100.0 >= WarnAtLossPercent) ? pal.Warning
							: pal.Accent;
						s.Children.Add(MakeCaption("Loss used", FormatMoneyShort(lossUsed) + " of " + FormatMoneyShort(MaxDailyLoss)));
						s.Children.Add(MakeBar(lossFrac, lossBrush));

						double targetProgress = Math.Max(0.0, realized);
						s.Children.Add(MakeCaption("Target", FormatMoneyShort(targetProgress) + " of " + FormatMoneyShort(DailyProfitTarget)));
						s.Children.Add(MakeBar(targetProgress / DailyProfitTarget, pal.Positive));
						bodyPanel.Children.Add(s);
					}

					// Footer: trade window state
					bodyPanel.Children.Add(MakeDivider());
					UIElement footer = MakeRow(scoped ? "Window (counting)" : "Trade window", windowInfo,
						pal.Muted, pal.Muted, DashboardFontSize - 1, FontWeights.Normal);
					((FrameworkElement)footer).Margin = new Thickness(10, 6, 10, 7);
					bodyPanel.Children.Add(footer);
				}
			}

			// --- Centre message ---
			if (scopedClosed)
			{
				// This chart's window is over (or not yet open): no limit / cooldown message here
				if (timeUntilStart.TotalMinutes > 1)
				{
					centerText.Text = string.Format("WINDOW CLOSED\nOpens at {0:HH:mm}{1} \u2014 in {2}",
						StartTime, tzSuffix, FormatSpan(timeUntilStart));
					centerText.Foreground = pal.Muted;
					centerText.FontSize = 30;
					centerText.Visibility = tabSelected ? Visibility.Visible : Visibility.Collapsed;

					if (dimOverlay != null && DimChartOnLimit && tabSelected)
						dimOverlay.Visibility = Visibility.Visible;
				}
				else
				{
					centerText.Visibility = Visibility.Collapsed;
				}
			}
			else if (limit)
			{
				switch (kind)
				{
					case LimitKind.ProfitTarget:
						centerText.Text = "DAILY TARGET REACHED\nGreat job \u2014 lock it in and call it a day";
						centerText.Foreground = pal.Positive;
						break;
					case LimitKind.WinStreak:
						centerText.Text = "WIN STREAK LIMIT REACHED\nGreat session \u2014 protect your gains";
						centerText.Foreground = pal.Positive;
						break;
					case LimitKind.MaxTrades:
						centerText.Text = "TRADE LIMIT REACHED\nThat's all your trades for today";
						centerText.Foreground = pal.Accent;
						break;
					default:
						centerText.Text = "DAILY LIMIT REACHED\nSTEP AWAY FROM THE SCREENS";
						centerText.Foreground = pal.Danger;
						break;
				}
				centerText.FontSize = 40;
				centerText.Visibility = tabSelected ? Visibility.Visible : Visibility.Collapsed;

				if (dimOverlay != null && DimChartOnLimit && tabSelected)
					dimOverlay.Visibility = Visibility.Visible;
			}
			else if (inCooldown)
			{
				centerText.Text = "COOLDOWN\nTake a breath \u2014 back in " + coolClock;
				centerText.Foreground = pal.Accent;
				centerText.FontSize = 34;
				centerText.Visibility = tabSelected ? Visibility.Visible : Visibility.Collapsed;

				if (dimOverlay != null && DimChartOnLimit && tabSelected)
					dimOverlay.Visibility = Visibility.Visible;
			}
			else if (outsideWindow && timeUntilStart.TotalMinutes > 1)
			{
				centerText.Text = string.Format("Outside trade window\nOpens at {0:HH:mm}{1} \u2014 in {2}",
					StartTime, tzSuffix, FormatSpan(timeUntilStart));
				centerText.Foreground = pal.Warning;
				centerText.FontSize = 30;
				centerText.Visibility = tabSelected ? Visibility.Visible : Visibility.Collapsed;

				if (dimOverlay != null && DimChartOnLimit && tabSelected)
					dimOverlay.Visibility = Visibility.Visible;
			}
			else
			{
				centerText.Visibility = Visibility.Collapsed;
			}
		}

		#region Properties
		// ---------------- 1. General ----------------
		[NinjaScriptProperty]
		[TypeConverter(typeof(NinjaTrader.NinjaScript.AccountNameConverter))]
		[Display(Name = "Fallback Account", Description = "Fallback only. The indicator tracks the account selected in this chart's Chart Trader and follows it when you switch. This account is used only when Chart Trader's account can't be read; the dashboard header then shows '(fallback)'.", GroupName = "1. General", Order = 1)]
		public string AccountName { get; set; }

		[NinjaScriptProperty]
		[Display(Name = "Ignored Accounts", Description = "Comma-separated account names with no limits, e.g. Sim101, Playback101. When the tracked account is on this list nothing is tracked and the dashboard shows 'Ignored, no limits'. Not case-sensitive.", GroupName = "1. General", Order = 2)]
		public string IgnoredAccounts { get; set; }

		[NinjaScriptProperty]
		[Display(Name = "Limit Mode", Description = "Quantity: trade count and streak limits only. Dollar: max daily loss and profit target only. Either: whichever limit is hit first.", GroupName = "1. General", Order = 3)]
		public icPATL_LimitMode ActiveLimitMode { get; set; }

		[NinjaScriptProperty]
		[RefreshProperties(RefreshProperties.All)]
		[Display(Name = "Use Account-Wide PnL", Description = "Off: P&L from this instrument's fills this session. On: the account's total realized P&L (all instruments, NinjaTrader's reset schedule). Limits always use realized (closed-trade) P&L.", GroupName = "1. General", Order = 4)]
		public bool UseAccountWidePnl { get; set; }

		[NinjaScriptProperty]
		[RefreshProperties(RefreshProperties.All)]
		[Display(Name = "Enable Trade Window", Description = "Only allow trading between the start and end time.", GroupName = "1. General", Order = 5)]
		public bool EnableTradeWindow { get; set; }

		[NinjaScriptProperty]
		[PropertyEditor("NinjaTrader.Gui.Tools.TimeEditorKey")]
		[Display(Name = "Start Time", Description = "When you are allowed to begin trading (in the window time zone).", GroupName = "1. General", Order = 6)]
		public DateTime StartTime { get; set; }

		[NinjaScriptProperty]
		[PropertyEditor("NinjaTrader.Gui.Tools.TimeEditorKey")]
		[Display(Name = "End Time", Description = "When you must stop trading (in the window time zone).", GroupName = "1. General", Order = 7)]
		public DateTime EndTime { get; set; }

		[NinjaScriptProperty]
		[Display(Name = "Window Time Zone", Description = "Time zone the start and end times are in. Daylight saving is handled automatically. 'NinjaTraderSetting' uses your NinjaTrader time zone.", GroupName = "1. General", Order = 8)]
		public icPATL_WindowTimeZone WindowTimeZone { get; set; }

		[NinjaScriptProperty]
		[RefreshProperties(RefreshProperties.All)]
		[Display(Name = "Count Only Trades In Window", Description = "Only count trades opened inside this chart's trade window (trade count, streaks, cooldown and, per the scope below, dollar limits). Lets two charts on the same instrument run separate rules in different windows. After the window ends the chart shows 'Window closed'. Shown when the trade window is enabled.", GroupName = "1. General", Order = 9)]
		public bool CountOnlyTradesInWindow { get; set; }

		[NinjaScriptProperty]
		[Display(Name = "Dollar Limits Scope", Description = "PerWindow: max daily loss and profit target count only this window's trades. WholeSession: they count every trade closed this session. Shown when Count Only Trades In Window is on and Use Account-Wide PnL is off.", GroupName = "1. General", Order = 10)]
		public icPATL_DollarScope DollarLimitsScope { get; set; }

		// ---------------- 2. Visuals (no NinjaScriptProperty: keeps the indicator label short) ----------------
		[Display(Name = "Show Dashboard Box", Description = "Toggle the dashboard on or off.", GroupName = "2. Visuals", Order = 1)]
		public bool ShowDashboardBox { get; set; }

		[Display(Name = "Theme", Description = "Dark, Light, or Custom (uses the custom colours below).", GroupName = "2. Visuals", Order = 2)]
		public icPATL_Theme DashboardTheme { get; set; }

		[Display(Name = "Box Location", Description = "Where the dashboard sits on the chart.", GroupName = "2. Visuals", Order = 3)]
		public icPATL_BoxPosition BoxLocation { get; set; }

		[Display(Name = "Start Compact", Description = "Start with only the header visible. Click the header to toggle.", GroupName = "2. Visuals", Order = 4)]
		public bool StartCompact { get; set; }

		[XmlIgnore]
		[Display(Name = "Custom Background", Description = "Dashboard background colour when Theme is Custom.", GroupName = "2. Visuals", Order = 5)]
		public Brush BoxColor { get; set; }

		[Browsable(false)]
		public string BoxColorSerializable
		{
			get { return Serialize.BrushToString(BoxColor); }
			set { BoxColor = Serialize.StringToBrush(value); }
		}

		[XmlIgnore]
		[Display(Name = "Custom Text", Description = "Dashboard text colour when Theme is Custom.", GroupName = "2. Visuals", Order = 6)]
		public Brush FontColor { get; set; }

		[Browsable(false)]
		public string FontColorSerializable
		{
			get { return Serialize.BrushToString(FontColor); }
			set { FontColor = Serialize.StringToBrush(value); }
		}

		[Range(9, 24)]
		[Display(Name = "Font Size", Description = "Base font size for the dashboard.", GroupName = "2. Visuals", Order = 7)]
		public int DashboardFontSize { get; set; }

		[Range(0, 100)]
		[Display(Name = "Background Opacity", Description = "Dashboard background opacity in % (text stays fully opaque).", GroupName = "2. Visuals", Order = 8)]
		public int BoxOpacity { get; set; }

		[Display(Name = "Dim Chart Behind Message", Description = "Darken the chart behind the on-chart message when a limit is reached, during a cooldown, or outside the trade window.", GroupName = "2. Visuals", Order = 9)]
		public bool DimChartOnLimit { get; set; }

		[Range(10, 95)]
		[Display(Name = "Dim Opacity", Description = "How dark the chart gets behind the on-chart message (%).", GroupName = "2. Visuals", Order = 10)]
		public int DimOpacity { get; set; }

		// ---------------- 3. Offsets & Thresholds ----------------
		[NinjaScriptProperty]
		[Range(1, int.MaxValue)]
		[Display(Name = "Max Total Trades", Description = "Maximum completed trades allowed per session.", GroupName = "3. Offsets & Thresholds", Order = 1)]
		public int MaxTotalTrades { get; set; }

		[NinjaScriptProperty]
		[Range(1, int.MaxValue)]
		[Display(Name = "Max Consecutive Wins", Description = "Stop trading after this many wins in a row.", GroupName = "3. Offsets & Thresholds", Order = 2)]
		public int MaxConsecutiveWins { get; set; }

		[NinjaScriptProperty]
		[Range(1, int.MaxValue)]
		[Display(Name = "Max Consecutive Losses", Description = "Stop trading after this many losses in a row.", GroupName = "3. Offsets & Thresholds", Order = 3)]
		public int MaxConsecutiveLosses { get; set; }

		[NinjaScriptProperty]
		[Range(1, double.MaxValue)]
		[Display(Name = "Max Daily Loss ($)", Description = "Stop trading once realized losses reach this amount.", GroupName = "3. Offsets & Thresholds", Order = 4)]
		public double MaxDailyLoss { get; set; }

		[NinjaScriptProperty]
		[Range(1, double.MaxValue)]
		[Display(Name = "Daily Profit Target ($)", Description = "Stop trading once realized profit reaches this amount.", GroupName = "3. Offsets & Thresholds", Order = 5)]
		public double DailyProfitTarget { get; set; }

		[NinjaScriptProperty]
		[Range(0, 240)]
		[Display(Name = "Cooldown Minutes", Description = "Pause for this many minutes after each losing trade. Shows a countdown and dims the chart. 0 = off.", GroupName = "3. Offsets & Thresholds", Order = 6)]
		public int CooldownMinutes { get; set; }

		// ---------------- 4. Alerts ----------------
		[NinjaScriptProperty]
		[Display(Name = "Warn One From Limit", Description = "Amber warning when one trade or one loss away from a quantity limit.", GroupName = "4. Alerts", Order = 1)]
		public bool WarnOneFromLimit { get; set; }

		[Display(Name = "Warn Before Win Limit", Description = "Also warn (amber + sound) when one win away from the max consecutive wins.", GroupName = "4. Alerts", Order = 2)]
		public bool WarnBeforeWinLimit { get; set; }

		[NinjaScriptProperty]
		[Range(0, 99)]
		[Display(Name = "Warn At Loss %", Description = "Amber warning when this % of the max daily loss is used. 0 = off.", GroupName = "4. Alerts", Order = 3)]
		public int WarnAtLossPercent { get; set; }

		[Display(Name = "Play Warning Sound", Description = "Play a sound when a new early warning appears.", GroupName = "4. Alerts", Order = 4)]
		public bool PlayWarningSound { get; set; }
		#endregion
	}

	// Hides settings that don't apply, so the panel only shows what is in effect.
	// Works with [RefreshProperties(RefreshProperties.All)] on the switches that change visibility.
	// Hidden settings keep their saved values; the code ignores them where they don't apply.
	public class icPATradeLimiterConverter : IndicatorBaseConverter
	{
		public override PropertyDescriptorCollection GetProperties(ITypeDescriptorContext context, object component, Attribute[] attrs)
		{
			icPATradeLimiter indicator = component as icPATradeLimiter;

			PropertyDescriptorCollection original = base.GetPropertiesSupported(context)
				? base.GetProperties(context, component, attrs)
				: TypeDescriptor.GetProperties(component, attrs);

			if (indicator == null || original == null)
				return original;

			bool window = indicator.EnableTradeWindow;
			bool scoped = window && indicator.CountOnlyTradesInWindow;

			PropertyDescriptorCollection adjusted = new PropertyDescriptorCollection(null);
			foreach (PropertyDescriptor pd in original)
			{
				if (pd.Name == "CountOnlyTradesInWindow" && !window) continue;
				if (pd.Name == "DollarLimitsScope" && (!scoped || indicator.UseAccountWidePnl)) continue;
				adjusted.Add(pd);
			}

			return adjusted;
		}

		public override bool GetPropertiesSupported(ITypeDescriptorContext context)
		{
			return true;
		}
	}
}

#region NinjaScript generated code. Neither change nor remove.

namespace NinjaTrader.NinjaScript.Indicators
{
	public partial class Indicator : NinjaTrader.Gui.NinjaScript.IndicatorRenderBase
	{
		private icPA.icPATradeLimiter[] cacheicPATradeLimiter;
		public icPA.icPATradeLimiter icPATradeLimiter(string accountName, string ignoredAccounts, icPATL_LimitMode activeLimitMode, bool useAccountWidePnl, bool enableTradeWindow, DateTime startTime, DateTime endTime, icPATL_WindowTimeZone windowTimeZone, bool countOnlyTradesInWindow, icPATL_DollarScope dollarLimitsScope, int maxTotalTrades, int maxConsecutiveWins, int maxConsecutiveLosses, double maxDailyLoss, double dailyProfitTarget, int cooldownMinutes, bool warnOneFromLimit, int warnAtLossPercent)
		{
			return icPATradeLimiter(Input, accountName, ignoredAccounts, activeLimitMode, useAccountWidePnl, enableTradeWindow, startTime, endTime, windowTimeZone, countOnlyTradesInWindow, dollarLimitsScope, maxTotalTrades, maxConsecutiveWins, maxConsecutiveLosses, maxDailyLoss, dailyProfitTarget, cooldownMinutes, warnOneFromLimit, warnAtLossPercent);
		}

		public icPA.icPATradeLimiter icPATradeLimiter(ISeries<double> input, string accountName, string ignoredAccounts, icPATL_LimitMode activeLimitMode, bool useAccountWidePnl, bool enableTradeWindow, DateTime startTime, DateTime endTime, icPATL_WindowTimeZone windowTimeZone, bool countOnlyTradesInWindow, icPATL_DollarScope dollarLimitsScope, int maxTotalTrades, int maxConsecutiveWins, int maxConsecutiveLosses, double maxDailyLoss, double dailyProfitTarget, int cooldownMinutes, bool warnOneFromLimit, int warnAtLossPercent)
		{
			if (cacheicPATradeLimiter != null)
				for (int idx = 0; idx < cacheicPATradeLimiter.Length; idx++)
					if (cacheicPATradeLimiter[idx] != null && cacheicPATradeLimiter[idx].AccountName == accountName && cacheicPATradeLimiter[idx].IgnoredAccounts == ignoredAccounts && cacheicPATradeLimiter[idx].ActiveLimitMode == activeLimitMode && cacheicPATradeLimiter[idx].UseAccountWidePnl == useAccountWidePnl && cacheicPATradeLimiter[idx].EnableTradeWindow == enableTradeWindow && cacheicPATradeLimiter[idx].StartTime == startTime && cacheicPATradeLimiter[idx].EndTime == endTime && cacheicPATradeLimiter[idx].WindowTimeZone == windowTimeZone && cacheicPATradeLimiter[idx].CountOnlyTradesInWindow == countOnlyTradesInWindow && cacheicPATradeLimiter[idx].DollarLimitsScope == dollarLimitsScope && cacheicPATradeLimiter[idx].MaxTotalTrades == maxTotalTrades && cacheicPATradeLimiter[idx].MaxConsecutiveWins == maxConsecutiveWins && cacheicPATradeLimiter[idx].MaxConsecutiveLosses == maxConsecutiveLosses && cacheicPATradeLimiter[idx].MaxDailyLoss == maxDailyLoss && cacheicPATradeLimiter[idx].DailyProfitTarget == dailyProfitTarget && cacheicPATradeLimiter[idx].CooldownMinutes == cooldownMinutes && cacheicPATradeLimiter[idx].WarnOneFromLimit == warnOneFromLimit && cacheicPATradeLimiter[idx].WarnAtLossPercent == warnAtLossPercent && cacheicPATradeLimiter[idx].EqualsInput(input))
						return cacheicPATradeLimiter[idx];
			return CacheIndicator<icPA.icPATradeLimiter>(new icPA.icPATradeLimiter(){ AccountName = accountName, IgnoredAccounts = ignoredAccounts, ActiveLimitMode = activeLimitMode, UseAccountWidePnl = useAccountWidePnl, EnableTradeWindow = enableTradeWindow, StartTime = startTime, EndTime = endTime, WindowTimeZone = windowTimeZone, CountOnlyTradesInWindow = countOnlyTradesInWindow, DollarLimitsScope = dollarLimitsScope, MaxTotalTrades = maxTotalTrades, MaxConsecutiveWins = maxConsecutiveWins, MaxConsecutiveLosses = maxConsecutiveLosses, MaxDailyLoss = maxDailyLoss, DailyProfitTarget = dailyProfitTarget, CooldownMinutes = cooldownMinutes, WarnOneFromLimit = warnOneFromLimit, WarnAtLossPercent = warnAtLossPercent }, input, ref cacheicPATradeLimiter);
		}
	}
}

namespace NinjaTrader.NinjaScript.MarketAnalyzerColumns
{
	public partial class MarketAnalyzerColumn : MarketAnalyzerColumnBase
	{
		public Indicators.icPA.icPATradeLimiter icPATradeLimiter(string accountName, string ignoredAccounts, icPATL_LimitMode activeLimitMode, bool useAccountWidePnl, bool enableTradeWindow, DateTime startTime, DateTime endTime, icPATL_WindowTimeZone windowTimeZone, bool countOnlyTradesInWindow, icPATL_DollarScope dollarLimitsScope, int maxTotalTrades, int maxConsecutiveWins, int maxConsecutiveLosses, double maxDailyLoss, double dailyProfitTarget, int cooldownMinutes, bool warnOneFromLimit, int warnAtLossPercent)
		{
			return indicator.icPATradeLimiter(Input, accountName, ignoredAccounts, activeLimitMode, useAccountWidePnl, enableTradeWindow, startTime, endTime, windowTimeZone, countOnlyTradesInWindow, dollarLimitsScope, maxTotalTrades, maxConsecutiveWins, maxConsecutiveLosses, maxDailyLoss, dailyProfitTarget, cooldownMinutes, warnOneFromLimit, warnAtLossPercent);
		}

		public Indicators.icPA.icPATradeLimiter icPATradeLimiter(ISeries<double> input , string accountName, string ignoredAccounts, icPATL_LimitMode activeLimitMode, bool useAccountWidePnl, bool enableTradeWindow, DateTime startTime, DateTime endTime, icPATL_WindowTimeZone windowTimeZone, bool countOnlyTradesInWindow, icPATL_DollarScope dollarLimitsScope, int maxTotalTrades, int maxConsecutiveWins, int maxConsecutiveLosses, double maxDailyLoss, double dailyProfitTarget, int cooldownMinutes, bool warnOneFromLimit, int warnAtLossPercent)
		{
			return indicator.icPATradeLimiter(input, accountName, ignoredAccounts, activeLimitMode, useAccountWidePnl, enableTradeWindow, startTime, endTime, windowTimeZone, countOnlyTradesInWindow, dollarLimitsScope, maxTotalTrades, maxConsecutiveWins, maxConsecutiveLosses, maxDailyLoss, dailyProfitTarget, cooldownMinutes, warnOneFromLimit, warnAtLossPercent);
		}
	}
}

namespace NinjaTrader.NinjaScript.Strategies
{
	public partial class Strategy : NinjaTrader.Gui.NinjaScript.StrategyRenderBase
	{
		public Indicators.icPA.icPATradeLimiter icPATradeLimiter(string accountName, string ignoredAccounts, icPATL_LimitMode activeLimitMode, bool useAccountWidePnl, bool enableTradeWindow, DateTime startTime, DateTime endTime, icPATL_WindowTimeZone windowTimeZone, bool countOnlyTradesInWindow, icPATL_DollarScope dollarLimitsScope, int maxTotalTrades, int maxConsecutiveWins, int maxConsecutiveLosses, double maxDailyLoss, double dailyProfitTarget, int cooldownMinutes, bool warnOneFromLimit, int warnAtLossPercent)
		{
			return indicator.icPATradeLimiter(Input, accountName, ignoredAccounts, activeLimitMode, useAccountWidePnl, enableTradeWindow, startTime, endTime, windowTimeZone, countOnlyTradesInWindow, dollarLimitsScope, maxTotalTrades, maxConsecutiveWins, maxConsecutiveLosses, maxDailyLoss, dailyProfitTarget, cooldownMinutes, warnOneFromLimit, warnAtLossPercent);
		}

		public Indicators.icPA.icPATradeLimiter icPATradeLimiter(ISeries<double> input , string accountName, string ignoredAccounts, icPATL_LimitMode activeLimitMode, bool useAccountWidePnl, bool enableTradeWindow, DateTime startTime, DateTime endTime, icPATL_WindowTimeZone windowTimeZone, bool countOnlyTradesInWindow, icPATL_DollarScope dollarLimitsScope, int maxTotalTrades, int maxConsecutiveWins, int maxConsecutiveLosses, double maxDailyLoss, double dailyProfitTarget, int cooldownMinutes, bool warnOneFromLimit, int warnAtLossPercent)
		{
			return indicator.icPATradeLimiter(input, accountName, ignoredAccounts, activeLimitMode, useAccountWidePnl, enableTradeWindow, startTime, endTime, windowTimeZone, countOnlyTradesInWindow, dollarLimitsScope, maxTotalTrades, maxConsecutiveWins, maxConsecutiveLosses, maxDailyLoss, dailyProfitTarget, cooldownMinutes, warnOneFromLimit, warnAtLossPercent);
		}
	}
}

#endregion
