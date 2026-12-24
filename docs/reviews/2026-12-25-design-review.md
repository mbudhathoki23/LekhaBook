# Design audit: Rudhra Lekha (localhost:5121), 2026-12-25

Mode: OPERATE (app), PERSUADE (landing). Driver: gstack headless Chromium. Test data only, throwaway database.

**Design score B- to A-. AI slop score B+ to A-.** Motion and performance were not graded.
Detector: 76 to 75 (static scan of the rendered DOM; cross-origin CSS not resolved). Sampled hits were MudBlazor internals or hidden reconnect UI; the white-on-white hits were not traced to an element, and the live contrast check found none.

First impression: a competent, calm ledger. The eye goes to the blue welcome banner, then the clock, then the balances. The balances should be first.

| Finding | Impact | Issue | Status | Commits |
|---|---|---|---|---|
| 001 | high | Stacked statement rows collided and showed empty amounts on phones | verified | b06fed7 |
| 002 | high | Entry list never said who an entry was with, and search ignored names | verified | cd6d98f, 246705e |
| 003 | high | Most pages had no h1 (so no focus on navigation) and three title styles | verified | bc9f48c, 4c079f9 |
| 004 | medium | Uppercase and sentence-case buttons mixed | verified | e3855cb |
| 005 | medium | Roboto named but not shipped, so Windows fell back to Arial | verified on Windows only | 919fd02 |
| 006 | medium | Search and filter boxes misaligned | verified | 63d9639, 335d82f |
| 007 | medium | Unstyled 22px file pickers in Settings | verified | ce5c4b4 |
| 008 | medium | Buttons under the plan's 48px touch target | best-effort: calendar days, dense inputs, thumbnails still smaller | 2141d57 |
| 009 | medium | Remove logo offered with no logo | reverted, deferred: 6 existing test cases rely on it | 3667a6f, db513c4 |
| 010 | medium | 'Running on Web (Web)' on the dashboard | verified | 30c693e |
| 011 | medium | Party balance tiles unusable by keyboard | verified | b37cf0e |
| 012 | medium | Money green/red defined twice with different mixes | verified | ec6341d |
| 013 | medium | Landing: tight headline tracking, boxed three-card grid | verified | 931896b |
| 014 | medium | Welcome banner with ticking clock outranks balances on dashboard and sign-in | deferred: owner's product choice | - |
| 015 | polish | Settings opens a page titled More; 'Choose an account' under Party; business(es), day(s) | deferred: needs copy in 7 languages | - |

Withdrawn: a dark-mode contrast failure was a measuring error (color-mix values misread).

Outside voices: Codex not installed (unavailable). Claude subagent agreed on 003, 008, 011 and 012; it also noted no radius/spacing token scale, mixed breakpoints and separate palettes for the public site.

Not covered: Android/iOS/Windows app, Nepali and other languages (the ?lang switch did not apply while signed in), Arabic RTL, print, screen readers, the independent cross-model visual gate.

Tests: UI 223, API 210, Application 168, Domain 161, Sync 76, Data 4 passed. One Data test failed under parallel load and passed alone.

> Design review found 15 issues, fixed 12. Design score B- to A-, AI slop score B+ to A-.
