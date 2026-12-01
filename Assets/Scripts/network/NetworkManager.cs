using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Networking;

public class NetworkManager : MonoBehaviour
{
    public event Action<LeaderboardResponse> LeaderboardLoaded;
    public event Action<string> LeaderboardFailed;
    public bool IsLocalOnly { get; private set; } = true;
    private bool loading;
    private bool refreshAgain;
    private bool requested;
    private float nextRefreshAt;

    private void OnEnable() { CloudSaveClient.ScoreUploaded += LoadLeaderboard; }
    private void OnDisable()
    {
        CloudSaveClient.ScoreUploaded -= LoadLeaderboard;
        StopAllCoroutines();
        loading = false;
        refreshAgain = false;
        requested = false;
    }

    private void Update()
    {
        // Refresh an opened leaderboard after connectivity changes, without new UI.
        if (requested && !loading && Time.unscaledTime >= nextRefreshAt) LoadLeaderboard();
    }

    public void LoadLeaderboard()
    {
        if (!isActiveAndEnabled) return;
        requested = true;
        nextRefreshAt = Time.unscaledTime + 10f;
        if (loading) { refreshAgain = true; return; }
        loading = true;
        StartCoroutine(GetLeaderboard());
    }

    private IEnumerator GetLeaderboard()
    {
        do
        {
            refreshAgain = false;
            if (IsLocalOnly) ShowPersonalScore();
            using (var request = UnityWebRequest.Get(ServerConfig.ApiBaseUrl + "/leaderboard"))
            {
                request.timeout = ServerConfig.RequestTimeoutSeconds;
                yield return request.SendWebRequest();
                LeaderboardResponse response = null;
                if (request.result == UnityWebRequest.Result.Success)
                {
                    try { response = JsonUtility.FromJson<LeaderboardResponse>(request.downloadHandler.text); }
                    catch (Exception) { }
                }
                if (Valid(response))
                {
                    IsLocalOnly = false;
                    foreach (var entry in response.attempts)
                        if (entry.playerId == ServerConfig.PlayerId)
                            CloudSaveClient.Instance.RecordPersonalScore(entry.level, entry.score, entry.name);
                    LeaderboardLoaded?.Invoke(response);
                }
                else
                {
                    // Never show other players from an old cached server response.
                    ShowPersonalScore();
                    LeaderboardFailed?.Invoke("Không kết nối server — chỉ hiển thị điểm của bạn.");
                }
            }
        } while (refreshAgain);
        loading = false;
    }

    private void ShowPersonalScore()
    {
        IsLocalOnly = true;
        var score = FindFirstObjectByType<GameScore>();
        var xp = FindFirstObjectByType<GameXP>();
        if (score != null)
            CloudSaveClient.Instance.RecordPersonalScore(xp != null ? xp.CurrentLevel : 1, score.Score);
        LeaderboardLoaded?.Invoke(CloudSaveClient.Instance.GetPersonalLeaderboard());
    }

    private static bool Valid(LeaderboardResponse response)
    {
        if (response == null || response.attempts == null) return false;
        foreach (var entry in response.attempts)
            if (entry == null || entry.rank < 1 || string.IsNullOrWhiteSpace(entry.name) ||
                entry.level < 1 || entry.level > 99 || entry.score < 0) return false;
        return true;
    }

    public void SendScore(long playerId, string runId, int level, int score) =>
        CloudSaveClient.Instance.EnqueueResult(new ScoreRequest
        { playerId = playerId, runId = runId, level = level, score = score });
}
