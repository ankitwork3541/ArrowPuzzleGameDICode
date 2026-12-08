using System;
using GoogleMobileAds.Api;
using GoogleMobileAds.Common;
using UnityEngine;

// On-demand rewarded ads (Unity RewardedAd.Load / Show). Load starts when the player asks —
// there is no preload cache, so the HUD can show a loading state. The reward is delivered
// only after the ad closes AND Google reported that the user earned it.
//
// A load that answers after the player stopped waiting is not thrown away: it is kept as a spare
// and shown straight away at the next hint tap (as long as it is younger than SpareMaxAgeSeconds).
// Throwing it away would count as a matched ad that was never shown, which lowers the show rate.
public class PromoRewardedUnit : MonoBehaviour
{
    private const float LoadTimeoutSeconds = 15f;

    // Google: loaded ads expire after one hour. A little margin keeps us clear of that edge.
    private const float SpareMaxAgeSeconds = 55f * 60f;

    private RewardedAd rewardedAd;
    private bool isLoading;
    private Coroutine timeoutRoutine;

    // A request whose caller already gave up (timeout) but whose answer has not arrived yet.
    private bool lateRequestPending;

    private RewardedAd spareAd;
    private float spareLoadedAt;

    public bool IsBusy => isLoading || rewardedAd != null;
    public bool IsLoading => isLoading;
    public bool IsReady => rewardedAd != null && rewardedAd.CanShowAd();

    public int RequestCount { get; private set; }
    public int FillCount { get; private set; }
    public int ImpressionCount { get; private set; }
    public int RewardEarnedCount { get; private set; }

    void OnDestroy()
    {
        StopTimeout();
        DestroyAd();
        DestroySpare();
    }

    // True when this call owns the request (success and failure arrive via the callbacks).
    public bool LoadAndShow(Action onCompletedWithReward, Action onClosedOrFailed, Action onOpening = null)
    {
        if (IsBusy)
        {
            Debug.LogWarning("[RewardedAd] Request ignored — a load or presentation is already in progress.");
            return false;
        }

        PromoManager manager = PromoManager.Instance;
        if (manager == null || !manager.Ready)
        {
            Debug.LogWarning("[RewardedAd] Cannot show ad — PromoManager not ready.");
            onClosedOrFailed?.Invoke();
            return true;
        }

        if (!manager.Settings.RewardedEnabled)
        {
            Debug.LogWarning("[RewardedAd] Rewarded ads disabled by config.");
            onClosedOrFailed?.Invoke();
            return true;
        }

        string unitId = manager.Settings.RewardedId;
        if (string.IsNullOrEmpty(unitId))
        {
            Debug.LogWarning("[RewardedAd] No rewarded unit ID configured.");
            onClosedOrFailed?.Invoke();
            return true;
        }

        var session = new Session(this, unitId, onCompletedWithReward, onClosedOrFailed, onOpening);

        RewardedAd spare = TakeSpare();
        if (spare != null)
        {
            Debug.Log("[RewardedAd] Using the ad that arrived late last time.");
            session.Present(spare);
            return true;
        }

        if (lateRequestPending)
        {
            // The last request is still on its way. A second one would only produce a second ad
            // that is never shown; its answer becomes the spare for the next tap instead.
            session.Fail("The previous request has not answered yet.");
            return true;
        }

        if (Application.internetReachability == NetworkReachability.NotReachable)
        {
            session.Fail("No internet connection.");
            return true;
        }

        isLoading = true;
        RequestCount++;

        StopTimeout();
        timeoutRoutine = StartCoroutine(TimeoutRoutine(() =>
        {
            if (isLoading)
            {
                lateRequestPending = true;
                session.Fail("Load timed out.");
            }
        }));

        Debug.Log("[RewardedAd] Requesting — unit " + unitId + ".");

        RewardedAd.Load(unitId, new AdRequest(), (RewardedAd loadedAd, LoadAdError error) =>
        {
            MobileAdsEventExecutor.ExecuteInUpdate(() =>
            {
                if (session.HasFinished)
                {
                    // The player stopped waiting. Keep a good late answer for the next tap.
                    lateRequestPending = false;
                    KeepAsSpare(loadedAd);
                    return;
                }

                StopTimeout();
                isLoading = false;

                if (error != null || loadedAd == null)
                {
                    session.Fail(error != null ? error.GetMessage() : "null ad returned");
                    return;
                }

                if (!loadedAd.CanShowAd())
                {
                    loadedAd.Destroy();
                    session.Fail("Loaded ad cannot be shown.");
                    return;
                }

                FillCount++;
                session.Present(loadedAd);
            });
        });

        return true;
    }

    // One hint request: the callbacks are called exactly once, whatever happens.
    private sealed class Session
    {
        private readonly PromoRewardedUnit unit;
        private readonly string unitId;
        private readonly Action onReward;
        private readonly Action onFail;
        private readonly Action onOpening;
        private bool rewardEarned;

        public bool HasFinished { get; private set; }

        public Session(PromoRewardedUnit unit, string unitId, Action onReward, Action onFail, Action onOpening)
        {
            this.unit = unit;
            this.unitId = unitId;
            this.onReward = onReward;
            this.onFail = onFail;
            this.onOpening = onOpening;
        }

        public void Fail(string reason)
        {
            if (HasFinished)
            {
                return;
            }

            HasFinished = true;
            unit.isLoading = false;
            unit.StopTimeout();
            unit.DestroyAd();
            Debug.LogWarning("[RewardedAd] Failed: " + reason);
            onFail?.Invoke();
        }

        void Succeed()
        {
            if (HasFinished)
            {
                return;
            }

            HasFinished = true;
            unit.isLoading = false;
            unit.StopTimeout();
            unit.DestroyAd();
            Debug.Log("[RewardedAd] Closed after reward earned.");
            onReward?.Invoke();
        }

        public void Present(RewardedAd ad)
        {
            unit.rewardedAd = ad;
            Debug.Log("[RewardedAd] Loaded. Presenting now.");

            ad.OnAdPaid += value => MobileAdsEventExecutor.ExecuteInUpdate(() =>
                PlayerAnalytics.AdRevenue("rewarded", unitId, value));

            ad.OnAdFullScreenContentOpened += () => MobileAdsEventExecutor.ExecuteInUpdate(() =>
            {
                unit.ImpressionCount++;
                Debug.Log("[RewardedAd] Full screen content opened.");
            });

            ad.OnAdFullScreenContentFailed += (AdError showErr) => MobileAdsEventExecutor.ExecuteInUpdate(() =>
                Fail(showErr != null ? showErr.GetMessage() : "Show error"));

            ad.OnAdFullScreenContentClosed += () => MobileAdsEventExecutor.ExecuteInUpdate(() =>
            {
                if (rewardEarned)
                {
                    Succeed();
                }
                else
                {
                    Fail("Closed without earning reward.");
                }
            });

            onOpening?.Invoke();

            ad.Show((Reward reward) => MobileAdsEventExecutor.ExecuteInUpdate(() =>
            {
                rewardEarned = true;
                unit.RewardEarnedCount++;
                Debug.Log("[RewardedAd] Reward earned: " + reward.Amount + " " + reward.Type);
            }));
        }
    }

    private void KeepAsSpare(RewardedAd late)
    {
        if (late == null)
        {
            return;
        }

        if (spareAd != null || !late.CanShowAd())
        {
            late.Destroy();
            return;
        }

        FillCount++;
        spareAd = late;
        spareLoadedAt = Time.realtimeSinceStartup;
        Debug.Log("[RewardedAd] A late ad arrived. Kept for the next hint.");
    }

    // The spare ad, or null when there is none or it is too old to show.
    private RewardedAd TakeSpare()
    {
        if (spareAd == null)
        {
            return null;
        }

        RewardedAd spare = spareAd;
        spareAd = null;

        if (Time.realtimeSinceStartup - spareLoadedAt > SpareMaxAgeSeconds || !spare.CanShowAd())
        {
            Debug.Log("[RewardedAd] The kept ad expired. Requesting a new one.");
            spare.Destroy();
            return null;
        }

        return spare;
    }

    private System.Collections.IEnumerator TimeoutRoutine(Action onTimeout)
    {
        yield return new WaitForSecondsRealtime(LoadTimeoutSeconds);
        timeoutRoutine = null;
        onTimeout?.Invoke();
    }

    private void StopTimeout()
    {
        if (timeoutRoutine != null)
        {
            StopCoroutine(timeoutRoutine);
            timeoutRoutine = null;
        }
    }

    public void DestroyAd()
    {
        if (rewardedAd != null)
        {
            rewardedAd.Destroy();
            rewardedAd = null;
        }
    }

    private void DestroySpare()
    {
        if (spareAd != null)
        {
            spareAd.Destroy();
            spareAd = null;
        }
    }
}
