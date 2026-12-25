# Motion review: Rudhra Lekha, 2026-12-25

Motion was left ungraded in the [design audit](2026-12-25-design-review.md). This review reads the shipped CSS and JavaScript; it lists findings and changes no code. The swipe actions and feedback added the same day are listed at the end.

**Verdict: C.** The app itself is calm. Almost all of its motion is in one place, the welcome banner, and that motion never stops and says nothing.

| # | Impact | Finding | Suggested fix |
|---|---|---|---|
| M1 | high | The banner's clock colons blink forever and its sheen slides forever, beside the balances. Blinking for more than 5 seconds with no control to stop it fails WCAG 2.2.2; only the system reduced-motion setting stops it here. | Remove `colonBlink` and `sheenSlide`. |
| M2 | medium | Every second the seconds digits jump up 5px and fade in, and `clockTick.js` forces a layout to restart that animation. It runs all day on a page people read numbers on. | Drop `digitTick`; let the text change. Consider dropping seconds (FINDING-014). |
| M3 | medium | The sheen animates `background-position`, which repaints the banner continuously, under two `backdrop-filter` layers. That costs battery on low-end phones. Not measured on a device. | Goes away with M1. |
| M4 | medium | The reconnect dialog has a 1.5s slide and endless ripples with no reduced-motion rule. | Turn both off under `prefers-reduced-motion: reduce`. |
| M5 | medium | MudBlazor's stylesheet has no `prefers-reduced-motion` rule, so its ripples, menus, drawers and progress bars ignore the setting. | Decide on an app-wide reduced-motion rule and test dialogs with it: a blanket `transition: none` can stop components that wait for the end of a transition. |
| M6 | polish | The banner and its date pills fade in on every visit to the dashboard, the screen opened most. | Remove, or play once per session. |

What works: the banner does honour reduced motion, the clock slows down in a hidden tab, and no list or page hides its content behind an entrance animation.

M1 to M3 and M6 all sit in the welcome banner, so they belong with the owner's open decision on FINDING-014.

## Added on 2026-12-25

- **Swipe actions** on entry rows (touch only): Edit, Attachments, Void. See D59 in [DECISIONS.md](../DECISIONS.md).
- **Feedback:** buttons and tiles press in slightly, dashboard bars grow once when they appear, and the entry just saved is tinted for about two seconds.
- Movement runs only under `prefers-reduced-motion: no-preference`. The tint is colour only, so it always shows.
- Durations and easing are the `--motion-*` tokens in `app.css`.

Checked in headless Chromium with an emulated Pixel 7 and real touch events. **Not checked on a physical phone, in the Android or iOS app, or in Safari.**
