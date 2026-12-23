# icPA - Trade Limiter for NinjaTrader 8

[![NinjaTrader 8](https://img.shields.io/badge/Platform-NinjaTrader%208-black.svg)](https://ninjatrader.com)
[![License: Personal Use](https://img.shields.io/badge/License-Personal%20Use-6E6E6E.svg)](#license)
[![Support: Buy Me a Coffee](https://img.shields.io/badge/Support-Buy%20Me%20a%20Coffee-FFDD00?logo=buy-me-a-coffee&logoColor=black)](https://buymeacoffee.com/icpriceaction)
[![YouTube Guide](https://img.shields.io/badge/YouTube-Watch%20Walkthrough-red.svg)](https://youtube.com/@icPriceAction)
[![Website](https://img.shields.io/badge/Website-icpriceaction.com-111213.svg)](https://icpriceaction.com)

A specialized Indicator engineered for Price Action day trading. It tracks your own fills on the selected account and shows your trade count, win/loss streaks and realized P&L against your daily limits in an on-chart dashboard, warns you before a limit is hit, and can optionally block new entries once you should stop.

---

## 📺 Video Walkthrough & Setup

Watch the complete breakdown of parameters, price action context, and chart examples on YouTube:

[![Watch the Video](assets/preview.png)](https://youtu.be/8Is4_H-t9RU)

> **[▶ Click here to watch the full YouTube walkthrough](https://youtu.be/8Is4_H-t9RU)**

---

## 🆕 What's New in v3.1.0

- **Follows your Chart Trader account:** the indicator now tracks the account selected in this chart's Chart Trader and switches with you when you change it. No need to pick the account in the indicator settings.
- **Limits per account:** each account keeps its own trade count, streaks, P&L, cooldown and limits, rebuilt from that account's fills for the day. Switch accounts and the dashboard shows that account's numbers.
- **Fallback Account:** the old Account Name setting is now Fallback Account. It is used only when Chart Trader's account can't be read, and the dashboard header then shows "(fallback)".
- **Ignored Accounts:** list the accounts you don't want limits on (for example a test Sim account). On an ignored account nothing is tracked and the dashboard shows "Ignored, no limits".

> Upgrading from v3.0.0: remove the indicator from your charts and add it again so the new setting appears.

---

## ☕ Support the Project

All tools by **icPriceAction** are **100% free and open-source for personal trading use**. There are no paywalls, subscriptions, or locked features and there never will be!

Developing, optimizing for zero latency on multiple charts/instruments, and maintaining documentation and releases takes a **considerable amount of personal time and ongoing effort**. 

If this tool saves you screen time, improves your execution, or cleans up your charts, buying a coffee is the best way to support continued development:

<p align="left">
  <a href="https://buymeacoffee.com/icpriceaction" target="_blank">
    <img src="https://cdn.buymeacoffee.com/buttons/v2/default-yellow.png" alt="Buy Me A Coffee" width="190">
  </a>
</p>

> **[☕ Support Development on Buy Me a Coffee](https://buymeacoffee.com/icpriceaction)**

---

## ⚡ Key Features

- **Session Limits From Your Real Fills:** Counts completed trades, consecutive wins and losses, and realized P&L (commissions included) from the Chart Trader account's executions for this instrument, or uses the account-wide realized P&L. Each account is tracked separately, and test accounts can be ignored. Limits use closed-trade P&L only; open P&L is shown for information and turns amber if closing now would breach your max daily loss.
- **Early Warnings, Cooldown & Trade Window:** Amber warning and sound when you are one trade or one loss from a limit, or when a set percentage of the max daily loss is used. Optional cooldown after each losing trade with a countdown, and an optional trading-hours window with its own time zone (daylight saving handled, follows the Playback clock).
- **One Rule Set Per Window:** With Count Only Trades In Window, each chart counts only the trades you opened inside its window, so you can keep different limits for different sessions. When a limit is reached, the chart dims behind a clear on-chart message, colour-coded by reason.
- **PATS & Context Aligned:** Designed for Price Action principles (Mack / Thomas Wade) and disciplined futures execution.
- **Zero Chart Lag:** Native C# execution optimized to prevent UI freezes on high-frequency 2000-tick ES/MES charts.
- **Clean Visuals:** Complementary default palette that preserves candlestick clarity without chart clutter.
- **Fully Customizable:** Configure colors, thresholds, offsets, and alerts via the native NT8 settings panel.

---

## ⚠️ Prerequisites & Data Requirements

- **Calculate: On Each Tick** (the default) is recommended. On Bar Close still tracks limits from your fills, but Open P&L and the session reset only update when a bar closes.
- A **connected account** is required. Tracking starts when the chart goes real-time and includes today's earlier fills for the instrument.
- **Visual and audible only.** The indicator never cancels, submits or closes orders. Sticking to the limits is up to you.
- **Window-only counting:** a trade belongs to the window where it was **opened**. A position opened before today's fills were loaded has no known entry time and is not counted.
- **Upgrading from v2.x:** remove the indicator from your charts and add it again so the new settings appear with their defaults.

---

## 📥 Installation Guide

1. Head to the **[Releases](https://github.com/icPriceAction/trade-limiter/releases)** tab of this repository.
2. Download the latest release `.zip` file.
   - *Note: Do NOT extract or unzip the file.*
3. Open **NinjaTrader 8**.
4. In the Control Center, navigate to:
   `Tools` ➔ `Import` ➔ `NinjaScript Add-On...`
5. Select the downloaded `.zip` file and click **Open**.
6. A success dialog will appear confirming the tool has been imported.
7. Open any chart, press `Ctrl + I`, find **icPA - Trade Limiter** in the **icPA** folder, and add it.

---

## ⚙️ Parameters & Configuration

Some settings only appear when they apply: **Count Only Trades In Window** needs the trade window enabled, and **Dollar Limits Scope** needs Count Only Trades In Window on and Use Account-Wide PnL off.

| Parameter | Group | Type | Default | Description |
| :--- | :--- | :--- | :--- | :--- |
| Fallback Account | 1. General | Account | Sim101 | Fallback only. Used when Chart Trader's account can't be read; the dashboard header then shows "(fallback)". |
| Ignored Accounts | 1. General | Text | (empty) | Comma-separated account names with no limits, e.g. `Sim101, Playback101`. Not case-sensitive. On an ignored account nothing is tracked and the dashboard shows "Ignored, no limits". |
| Limit Mode | 1. General | Quantity / Dollar / Either | Either | Quantity: trade count and streak limits only. Dollar: max daily loss and profit target only. Either: whichever limit is hit first. |
| Use Account-Wide PnL | 1. General | Bool | False | Off: P&L from this instrument's fills this session. On: the account's total realized P&L (all instruments, NinjaTrader's reset schedule). |
| Enable Trade Window | 1. General | Bool | False | Only allow trading between the start and end time. |
| Start Time | 1. General | Time | 09:30 | When you are allowed to begin trading (in the window time zone). |
| End Time | 1. General | Time | 12:00 | When you must stop trading (in the window time zone). |
| Window Time Zone | 1. General | List | USEastern | Time zone of the start and end times (US Eastern, US Central, US Pacific, London, Central Europe, Tokyo, Sydney, or your NinjaTrader setting). Daylight saving is handled automatically. |
| Count Only Trades In Window | 1. General | Bool | False | Only count trades opened inside this chart's window (trade count, streaks, cooldown and, per the scope below, dollar limits). After the window ends the chart shows "Window closed". |
| Dollar Limits Scope | 1. General | PerWindow / WholeSession | PerWindow | PerWindow: max daily loss and profit target count only this window's trades. WholeSession: they count every trade closed this session. |
| Show Dashboard Box | 2. Visuals | Bool | True | Toggle the dashboard on or off. |
| Theme | 2. Visuals | Dark / Light / Custom | Dark | Dashboard colour theme. Custom uses the two custom colours below. |
| Box Location | 2. Visuals | List | BottomLeft | Where the dashboard sits: top or bottom, left, center or right. Bottom positions sit above the time axis. |
| Start Compact | 2. Visuals | Bool | False | Start with only the header visible. Click the header to collapse or expand. |
| Custom Background | 2. Visuals | Brush | #D8DADC | Dashboard background colour when Theme is Custom. |
| Custom Text | 2. Visuals | Brush | #111213 | Dashboard text colour when Theme is Custom. |
| Font Size | 2. Visuals | Int (9–24) | 12 | Base font size for the dashboard. |
| Background Opacity | 2. Visuals | Int (0–100) | 92 | Dashboard background opacity in % (text stays fully opaque). |
| Dim Chart Behind Message | 2. Visuals | Bool | True | Darken the chart behind the on-chart message when a limit is reached, during a cooldown, or outside the trade window. |
| Dim Opacity | 2. Visuals | Int (10–95) | 60 | How dark the chart gets behind the on-chart message (%). |
| Max Total Trades | 3. Offsets & Thresholds | Int (≥ 1) | 5 | Maximum completed trades allowed per session (or per window with window-only counting). |
| Max Consecutive Wins | 3. Offsets & Thresholds | Int (≥ 1) | 3 | Stop trading after this many wins in a row. |
| Max Consecutive Losses | 3. Offsets & Thresholds | Int (≥ 1) | 2 | Stop trading after this many losses in a row. |
| Max Daily Loss ($) | 3. Offsets & Thresholds | Double (≥ 1) | 200 | Stop trading once realized losses reach this amount. |
| Daily Profit Target ($) | 3. Offsets & Thresholds | Double (≥ 1) | 300 | Stop trading once realized profit reaches this amount. |
| Cooldown Minutes | 3. Offsets & Thresholds | Int (0–240) | 0 | Pause for this many minutes after each losing trade, with a countdown. 0 = off. |
| Warn One From Limit | 4. Alerts | Bool | True | Amber warning when one trade or one loss away from a quantity limit. |
| Warn Before Win Limit | 4. Alerts | Bool | False | Also warn when one win away from the max consecutive wins. |
| Warn At Loss % | 4. Alerts | Int (0–99) | 75 | Amber warning when this % of the max daily loss is used. 0 = off. |
| Play Warning Sound | 4. Alerts | Bool | True | Play a sound when a new early warning appears. |

---

## 📝 Changelog

- **v3.1.0** (2026-12-23) - Tracks the account selected in Chart Trader and follows it when you switch; limits are tracked per account. "Account Name" is now "Fallback Account", used only when Chart Trader's account can't be read. New Ignored Accounts setting.
- **v3.0.0** (2026-12-22) - **Breaking:** order blocking removed (Block Entries After Limit, Block Entries Outside Window, Block Entries During Cooldown); the tool is now visual and audible only. New Count Only Trades In Window and Dollar Limits Scope settings; "Window closed" display after a chart's window ends; settings that don't apply are hidden; bottom dashboard positions now sit above the time axis.
- **v2.3.2** (2023-09-23) - Initial public release. Cleaned and optimized by icPriceAction.
- **v2.3.1** (date unknown) - Loss cooldown with countdown and optional entry blocking; a blocked fill is undone only once across several charts; blocked limit-order cancels retry, plus a once-a-second sweep.
- **v2.3.0** (date unknown) - Limits use realized P&L only (open P&L is display-only and turns amber when closing would breach the max loss); chart dimming; blocking-only enforcement that never closes held positions; optional win-streak warning; reason-coloured limit message; window follows the Playback clock.
- **v2.2.0** (date unknown) - Redesigned dashboard (Dark/Light/Custom themes, compact mode, progress bars); trade window with its own time zone; early warnings with sound.
- **v2.1.0** (date unknown) - Per-instrument session P&L from own fills (or account-wide P&L); session start from the trading session template; thread-safe state; latched limits; optional entry blocking after the limit and outside the trade window.

---

## 🐛 Bug Reports & Feature Requests

Found an issue or have an enhancement idea?
Please submit an issue on the [Issues tab](https://github.com/icPriceAction/trade-limiter/issues).

---

## License

Free for personal trading use. Commercial resale, redistribution, or repackaging is strictly prohibited. See [LICENSE](LICENSE).

---

## ⚖️ Disclaimer

Futures trading involves substantial risk of loss and is not suitable for every investor. All indicators, drawing tools, strategies, and documentation provided by **icPriceAction** are for educational and analytical purposes only. Nothing herein constitutes financial or investment advice. Automated strategies can lose money and may behave differently in live markets than in simulation or backtests.

NinjaTrader® is a registered trademark of NinjaTrader, LLC. icPriceAction is an independent developer with no official affiliation to NinjaTrader, LLC.