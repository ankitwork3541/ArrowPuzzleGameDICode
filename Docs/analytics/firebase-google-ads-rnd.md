# R&D: Firebase + Google Ads App campaign tracking (installs, ad revenue, events)

Date: 2026-12-08. Status: research only, nothing implemented from this doc yet.

## 1. What the game already has (release 1.0.2, code 4)

| Item | State | Where |
|---|---|---|
| Firebase Unity SDK | 14.2.0 (`com.google.firebase.app`, `.analytics`), EDM4U 1.2.190 | `Packages/manifest.json` |
| Ads SDK | GMA Next-Gen `ads-mobile-sdk` 1.3.1, UMP 4.0.0 | `Assets/GoogleMobileAds` |
| Init order | Firebase first, then UMP, then `MobileAds.Initialize` | `PromoManager.Start` |
| Auto events | `first_open`, `session_start`, `screen_view`, `ad_impression` (logged by the GMA SDK itself, origin `am`) | seen in logcat on a phone |
| Game events | `level_start`, `level_end` (success), `level_up`, `level_<n>_complete` (5/10/20/50/100), `hint_used` | `PlayerAnalytics.cs` |
| Manual ad revenue | `PlayerAnalytics.AdRevenue` from every `OnAdPaid`, **off** (`analytics.log_ad_revenue`) to avoid double counting | `Promo*Unit.cs` |
| Consent mode defaults | **none** in the manifest | (gap, see 3.2) |
| Uncommitted | Editor guard + exception catch in `PlayerAnalytics.cs` | working tree |

So the base is already the official approach. The remaining work is mostly console linking plus three code gaps.

## 2. How Google Ads gets each number (official path)

### 2.1 Valid installs
- Android + Google Play: Google Ads counts installs **codeless from Google Play** (recorded at download) once the
  Play app is linked to the Google Ads account. Firebase `first_open` can also be imported.
- Count only **one** of them as the primary install conversion, or installs double up.
  Recommendation: Google Play install = primary, `first_open` = secondary (observe only).
- Attribution: click-through installs within 30 days. Firebase uses the Play Install Referrer + Advertising ID;
  both come in through the Firebase Analytics Android dependency (`AD_ID` permission is merged automatically;
  to verify on the next build's merged manifest).

### 2.2 In-app actions (quality installs)
- Firebase/GA4 events marked as **key events** in GA4, then imported into Google Ads as conversions.
- Good candidates already logged: `level_10_complete` (or 5/20), `level_end`. App campaigns for installs can then
  use "tCPA in-app action" bidding.
- Google Ads imports by event name only, which is why milestone events have their own names (already done).

### 2.3 Ad revenue (tROAS for ad revenue, "ARO")
Source: Google Ads Help "About tROAS for ad revenue".
- The app must bid on Google Analytics events and earn "a significant majority or entirety" of revenue from ads
  (true for this game).
- Revenue must arrive in GA4 as the **`ad_impression`** event with `value` + `currency`:
  - AdMob units: link AdMob to Firebase and turn on **impression-level ad revenue** in AdMob; the GMA SDK's own
    `ad_impression` then carries the revenue. No code.
  - Ad Manager / AdX units (`/network/unit`, which the parser now accepts): Google lists Ad Manager as supported
    through a separate "iLTV pingback" method, not the AdMob link. If the live units turn out to be Ad Manager, we
    check on a device (DebugView) whether the automatic `ad_impression` has a `value`; if not, switch
    `analytics.log_ad_revenue` on (code already exists) and make sure the auto one has no value, so it is not
    counted twice.
- In GA4 mark `ad_impression` as a key event, import to Google Ads, create an App campaign with tROAS and pick
  `ad_impression`. `ad_impression` is reserved for ARO campaigns. Conversion count column shows 0 for it; read the
  conversion value columns.
- Only GA4 (SDK) data is used for attribution, not server-side Measurement Protocol.

## 3. Gaps found

### 3.1 Console linking (developer, no code)
1. Firebase project `arrow-dragon-game` linked to the GA4 property (normally automatic).
2. AdMob app linked to Firebase (or GA4 Admin > AdMob links) and **impression-level ad revenue ON**.
3. GA4 property linked to Google Ads; Play Console app linked to Google Ads.
4. GA4: mark `ad_impression`, `level_10_complete` (and other milestones) as key events.
5. Google Ads: import those, set Google Play installs as primary install conversion.
6. Real AdMob App ID + real ad units (still test values) - **nothing is tracked as revenue with test ads**.

### 3.2 Consent mode v2 (code + one AdMob setting)
- Since March 2024 Google Ads needs consent mode signals (`ad_user_data`, `ad_personalization`) for EEA/UK users;
  without them those users' conversions and audiences are not usable.
- UMP (3.2.0+, we have 4.0.0) calls the Firebase consent APIs **only when consent mode is enabled in AdMob >
  Privacy & messaging > European regulations message settings**, and only for users who were shown that message.
- Google's guidance: also set **default** consent values for everyone else. "By default, no consent mode values
  are set." Default keys (Android `AndroidManifest` meta-data): `google_analytics_default_allow_analytics_storage`,
  `..._ad_storage`, `..._ad_user_data`, `..._ad_personalization_signals`; for the last two the value
  `eu_consent_policy` denies only in EU-policy regions until UMP updates it.
- **Verified 2026-12-08 in the library itself** (`play-services-measurement` 24.0.0 from the Gradle cache): all
  four `google_analytics_default_allow_*` strings, `eu_consent_policy`, `google_analytics_tcf_data_enabled` and the
  `IABTCF_*` keys (`IABTCF_PurposeConsents`, `IABTCF_EnableAdvertiserConsentMode`, ...) are read by the SDK, so
  Firebase also picks up UMP's stored TCF answer by itself.
- Done: `Assets/Plugins/Android/AnalyticsConsent.androidlib` sets analytics_storage + ad_storage = true and
  ad_user_data + ad_personalization_signals = `eu_consent_policy`. No `SetConsent` code: UMP (with the Privacy &
  messaging consent mode toggle ON) and the TCF read cover EEA answers. Developer must turn that toggle on.

### 3.3 Verification on a device (no code)
- `adb shell setprop debug.firebase.analytics.app in.dicodeinfotech.arrowdragonpuzzle` then Firebase DebugView:
  check `first_open`, level events, the win-path events (never seen yet), `ad_impression` with `value`/`currency`
  once real units serve, and the consent state.

### 3.4 Optional, later
- Crashlytics (crash-free rate also helps Play ranking) - separate decision.
- iOS: on-device conversion measurement / ATT - not relevant while Android only.

## 4. Proposed implementation order
1. Consent defaults manifest + (if needed) SetConsent fallback; EditMode test for the mapping.
2. Optional: one more engagement event if the developer wants a different campaign goal.
3. Build code 5, DebugView pass on the phone, evidence in `production/qa/evidence/`.
4. Developer does the console steps in 3.1 (checklist handed over).

## Sources
- Google Ads Help, About tROAS for ad revenue: https://support.google.com/google-ads/answer/13799577
- Google Analytics Help, Link AdMob to Google Analytics: https://support.google.com/analytics/answer/16223891
- Google Ads Help, Measure app conversions with Google Play: https://support.google.com/google-ads/answer/6255257
- Google Ads Help, Finding the right mobile app users: https://support.google.com/google-ads/answer/6167168
- Google Ads Help, Firebase conversions for App campaigns: https://support.google.com/google-ads/answer/9260620
- Google tag platform, Consent mode for apps: https://developers.google.com/tag-platform/security/guides/app-consent?platform=android
- UMP Android release notes (3.2.0 Firebase consent): https://developers.google.com/admob/android/privacy/release-notes
- AdMob Help, European regulations messages: https://support.google.com/admob/answer/10114014
- Firebase Unity SDK release notes: https://firebase.google.com/support/release-notes/unity
