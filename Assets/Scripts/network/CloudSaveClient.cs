using System;
using System.Collections;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

// One persistent owner for local storage and background network work.
public class CloudSaveClient : MonoBehaviour
{
    private static CloudSaveClient instance;
    public static CloudSaveClient Instance
    {
        get
        {
            if (instance == null) new GameObject("CloudSaveClient").AddComponent<CloudSaveClient>();
            return instance;
        }
    }

    public static event Action ScoreUploaded;
    public bool Busy => syncing || loadingCloud;
    public bool IsReady { get; private set; }
    public bool RunEnded { get; private set; }
    public string RunId { get; private set; }
    public long Revision => store.State.serverRevision;
    public string Status { get; private set; }
    public bool CanChangeScene => !loadingCloud;
    public bool HasLocalSave => store != null && store.HasCheckpoint;
    public int PendingScoreCount => store.State.pendingScores.Count;
    public string LocalSavePath => store.Path;
    public bool LoadingCloud => loadingCloud;

    private LocalSaveStore store;
    private bool syncing;
    private bool loadingCloud;
    private bool networkFailed;
    private float nextSyncAt;
    private float retryDelay = 5f;
    private string SaveUrl => ServerConfig.ApiBaseUrl + "/players/" + ServerConfig.PlayerId + "/save";

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics() { instance = null; ScoreUploaded = null; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Bootstrap() { var client = Instance; }

    private void Awake()
    {
        if (instance != null && instance != this) { Destroy(gameObject); return; }
        instance = this;
        DontDestroyOnLoad(gameObject);
        store = new LocalSaveStore(Path.Combine(ServerConfig.ProfileDirectory, "savegame.json"));
        Status = store.ReadWarning ?? (HasLocalSave ? "Đã có checkpoint trên máy." : "Sẵn sàng chơi offline.");
        MigratePendingScore();
        SeedPersonalScore();
    }

    private IEnumerator Start()
    {
        while (true)
        {
            if (!loadingCloud && Time.unscaledTime >= nextSyncAt)
            {
                syncing = true;
                networkFailed = false;
                yield return SyncOnce();
                syncing = false;
                retryDelay = networkFailed ? Mathf.Min(retryDelay * 2f, 60f) : 5f;
                nextSyncAt = Time.unscaledTime + (networkFailed ? retryDelay : 15f);
            }
            yield return new WaitForSecondsRealtime(1f);
        }
    }

    public void BeginNewRun(Action<bool> onReady)
    {
        // Starting a run does not delete the previous checkpoint or wait for HTTP.
        RunId = Guid.NewGuid().ToString("D");
        IsReady = true;
        RunEnded = false;
        Report("Trận mới sẵn sàng. Checkpoint sẽ được lưu trên máy.");
        onReady?.Invoke(true);
    }

    public void SaveGame(SaveData data, int level = 1)
    {
        if (!IsReady || RunEnded || !SaveValidation.IsValid(data) || data.runId != RunId)
        {
            Report("Không thể lưu: checkpoint không hợp lệ hoặc trận đã kết thúc.");
            return;
        }
        var snapshot = LocalSaveStore.Clone(data);
        if (!Commit(state =>
        {
            state.checkpoint = snapshot;
            state.saveId = Guid.NewGuid().ToString("D");
            state.dirty = true;
            UpdatePersonalBest(state, level, data.score);
        })) return;
        Report("Đã lưu trên máy. Đang đồng bộ server khi kết nối được.");
        RequestSync();
    }

    public void LoadGame(Action<SaveData> onLoaded)
    {
        // The existing Load button always tries the server, with a bounded timeout.
        // A failed request falls back to the durable local checkpoint below.
        LoadCloudGame(onLoaded);
    }

    public void LoadLocalGame(Action<SaveData> onLoaded)
    {
        if (loadingCloud || !HasLocalSave)
        {
            Report(loadingCloud ? "Đang tải bản server." : "Chưa có checkpoint local có thể tiếp tục.");
            onLoaded?.Invoke(null);
            return;
        }
        Activate(store.State.checkpoint);
        Report("Đã tải checkpoint từ máy.");
        onLoaded?.Invoke(LocalSaveStore.Clone(store.State.checkpoint));
    }

    public void LoadCloudGame(Action<SaveData> onLoaded)
    {
        if (loadingCloud) { onLoaded?.Invoke(null); return; }
        loadingCloud = true;
        StartCoroutine(ReadCloudForLoad(onLoaded));
    }

    private IEnumerator ReadCloudForLoad(Action<SaveData> onLoaded)
    {
        while (syncing) yield return null;
        string before = store.State.saveId;
        Report("Đang tải server... Nếu lỗi sẽ dùng checkpoint local.");
        CloudSaveResponse remote = null;
        yield return ReadRemote(value => remote = value);
        SaveData loaded = null;
        if (remote != null && remote.isCompleted && remote.saveData != null)
        {
            Commit(state =>
            {
                if (!state.completedRuns.Contains(remote.saveData.runId)) state.completedRuns.Add(remote.saveData.runId);
                if (state.checkpoint != null && state.checkpoint.runId == remote.saveData.runId)
                    state.dirty = false;
            });
        }
        if (remote != null && !remote.isCompleted && SaveValidation.IsValid(remote.saveData) &&
            !store.State.completedRuns.Contains(remote.saveData.runId) && before == store.State.saveId)
        {
            // Retain the complete local state before an explicit cloud replacement.
            if (BackupLocal() && Commit(state =>
            {
                state.checkpoint = remote.saveData;
                state.saveId = ValidOperationId(remote.operationId);
                state.serverRevision = remote.revision;
                state.dirty = false;
                state.conflict = false;
                state.upload = null;
            }))
            {
                loaded = LocalSaveStore.Clone(store.State.checkpoint);
                Report("Đã tải server và lưu bản sao trên máy.");
            }
        }
        if (loaded == null && HasLocalSave)
        {
            loaded = LocalSaveStore.Clone(store.State.checkpoint);
            Report("Không tải được checkpoint server phù hợp. Đã dùng bản local.");
        }
        else if (loaded == null)
            Report("Chưa có checkpoint có thể tiếp tục. Bạn vẫn có thể chọn New Game.");
        loadingCloud = false;
        if (loaded != null) Activate(loaded);
        onLoaded?.Invoke(loaded);
    }

    private void Activate(SaveData data)
    {
        RunId = data.runId;
        RunEnded = false;
        IsReady = true;
    }

    public void SubmitResult(int level, int score)
    {
        EnqueueResult(new ScoreRequest
        {
            playerId = ServerConfig.PlayerId, runId = RunId, level = level, score = score
        });
    }

    public void EnqueueResult(ScoreRequest result)
    {
        if (!SaveValidation.IsValid(result) || result.playerId != ServerConfig.PlayerId)
        { Report("Không thể lưu kết quả: dữ liệu không hợp lệ."); return; }
        if (store.State.completedRuns.Contains(result.runId)) { RequestSync(); return; }
        if (!Commit(state =>
        {
            state.pendingScores.Add(LocalSaveStore.Clone(result));
            UpdatePersonalBest(state, result.level, result.score);
            state.completedRuns.Add(result.runId);
            if (state.checkpoint != null && state.checkpoint.runId == result.runId) state.dirty = false;
            // Keep an in-flight request until its outcome is known, even if the run
            // just ended. Sync sends it before the final result, in order.
        })) return;
        if (result.runId == RunId) RunEnded = true;
        Report("Đã lưu điểm trên máy. Sẽ gửi leaderboard khi kết nối được server.");
        RequestSync();
    }

    public void RetryPendingScore() => RequestSync();
    public void RequestSync() { retryDelay = 5f; nextSyncAt = 0f; }
    private void OnApplicationFocus(bool focused) { if (focused) RequestSync(); }

    private IEnumerator SyncOnce()
    {
        if (ServerConfig.PlayerId <= 0) yield break;
        if (store.State.serverRevision < 0 || store.State.conflict)
        {
            yield return ReconcileRevision();
            if (networkFailed || store.State.serverRevision < 0 || store.State.conflict) yield break;
        }

        yield return UploadPendingCheckpoint();
        if (networkFailed) yield break;
        if (store.State.conflict && !loadingCloud)
        {
            // Save means keep this local snapshot on both stores. Resolve a stale
            // cloud revision automatically, retaining a backup, then retry once.
            yield return ReconcileRevision();
            if (!networkFailed && !store.State.conflict) yield return UploadPendingCheckpoint();
        }
        if (networkFailed) yield break;

        // Scores from multiple offline runs survive restarting and scene changes.
        while (store.State.pendingScores.Count > 0)
        {
            var score = LocalSaveStore.Clone(store.State.pendingScores[0]);
            using (var request = JsonRequest(ServerConfig.ApiBaseUrl + "/scores", "POST", JsonUtility.ToJson(score)))
            {
                yield return request.SendWebRequest();
                if (request.result == UnityWebRequest.Result.Success)
                {
                    if (!Commit(state => state.pendingScores.RemoveAll(item =>
                        item.runId == score.runId && item.playerId == score.playerId))) yield break;
                    Report("Đã đồng bộ điểm lên leaderboard.");
                    ScoreUploaded?.Invoke();
                }
                else if (request.responseCode == 400 || request.responseCode == 409)
                {
                    // Preserve rejected data for diagnosis without blocking later runs.
                    if (!Commit(state =>
                    {
                        state.rejectedScores.Add(score);
                        state.pendingScores.RemoveAll(item => item.runId == score.runId);
                    })) yield break;
                    Report("Server từ chối một kết quả. Đã giữ kết quả trong file local để kiểm tra.");
                }
                else { NetworkError(request); yield break; }
            }
        }
    }

    private IEnumerator UploadCheckpoint()
    {
        var upload = LocalSaveStore.Clone(store.State.upload);
        using (var request = JsonRequest(SaveUrl, "PUT", JsonUtility.ToJson(upload)))
        {
            yield return request.SendWebRequest();
            var ack = request.result == UnityWebRequest.Result.Success
                ? Parse<SaveAcknowledgement>(request.downloadHandler.text) : null;
            if (ack != null && ack.operationId == upload.operationId && ack.revision == upload.expectedRevision + 1)
            {
                if (!Commit(state =>
                {
                    state.serverRevision = ack.revision;
                    if (state.saveId == upload.operationId) state.dirty = false;
                    if (state.upload != null && state.upload.operationId == upload.operationId) state.upload = null;
                })) yield break;
                Report(store.State.dirty ? "Đã đồng bộ bản trước. Bản local mới đang chờ gửi." :
                    "Đã lưu trên máy và đồng bộ server.");
            }
            else if (request.responseCode == 409)
            {
                Commit(state => state.conflict = true);
                Report("Đã lưu local. Đang cập nhật phiên bản server để đồng bộ lại.");
            }
            else NetworkError(request);
        }
    }

    private IEnumerator UploadPendingCheckpoint()
    {
        if (store.State.conflict || (store.State.upload == null && !store.State.dirty)) yield break;
        if (store.State.upload == null && !Commit(state =>
        {
            state.upload = new CloudSaveRequest
            {
                operationId = state.saveId,
                expectedRevision = state.serverRevision,
                saveData = LocalSaveStore.Clone(state.checkpoint)
            };
        })) yield break;
        yield return UploadCheckpoint();
    }

    private IEnumerator ReconcileRevision()
    {
        CloudSaveResponse remote = null;
        yield return ReadRemote(value => remote = value);
        if (remote == null) yield break;
        bool replacing = store.State.dirty || store.State.upload != null;
        if (replacing && remote.saveData != null)
        {
            string archive = Path.Combine(ServerConfig.ProfileDirectory,
                "cloud-before-replace-" + Guid.NewGuid().ToString("N") + ".json");
            if (!AtomicJsonFile.TryWrite(archive, remote, out string error))
            {
                networkFailed = true;
                Report("Không tạo được bản dự phòng server: " + error);
                yield break;
            }
        }
        if (!Commit(state =>
        {
            state.serverRevision = remote.revision;
            state.conflict = false;
            // An uncertain request reaches this path only after a real 409. Its
            // latest local replacement gets a fresh operation ID and a fresh CAS.
            if (replacing)
            {
                state.upload = null;
                if (state.dirty) state.saveId = Guid.NewGuid().ToString("D");
            }
            if (state.checkpoint == null && remote.saveData != null)
            {
                state.checkpoint = remote.saveData;
                state.saveId = ValidOperationId(remote.operationId);
            }
            if (remote.isCompleted && remote.saveData != null)
            {
                if (!state.completedRuns.Contains(remote.saveData.runId)) state.completedRuns.Add(remote.saveData.runId);
                if (state.checkpoint != null && state.checkpoint.runId == remote.saveData.runId) state.dirty = false;
            }
        })) networkFailed = true;
    }

    public void RecordPersonalScore(int level, int score, string playerName = null)
    {
        if (score < 0 || level < 1 || level > 99) return;
        bool better = score > store.State.personalBestScore ||
            (score == store.State.personalBestScore && level > store.State.personalBestLevel);
        bool renamed = !string.IsNullOrWhiteSpace(playerName) && playerName != store.State.playerName;
        if (!better && !renamed) return;
        Commit(state =>
        {
            UpdatePersonalBest(state, level, score);
            if (renamed) state.playerName = playerName;
        });
    }

    public LeaderboardResponse GetPersonalLeaderboard()
    {
        return new LeaderboardResponse
        {
            attempts = new[] { new LeaderboardEntry
            {
                playerId = ServerConfig.PlayerId,
                rank = 1,
                name = string.IsNullOrWhiteSpace(store.State.playerName) ? ServerConfig.DisplayName : store.State.playerName,
                level = Math.Max(1, store.State.personalBestLevel),
                score = store.State.personalBestScore
            } }
        };
    }

    private static void UpdatePersonalBest(LocalSaveState state, int level, int score)
    {
        if (score > state.personalBestScore || (score == state.personalBestScore && level > state.personalBestLevel))
        {
            state.personalBestScore = Math.Max(0, score);
            state.personalBestLevel = Math.Min(99, Math.Max(1, level));
        }
    }

    private void SeedPersonalScore()
    {
        // Migrate profiles created before personal records were retained separately
        // from the upload queue. A queued result remains personal after upload.
        var copy = LocalSaveStore.Clone(store.State);
        if (copy.checkpoint != null) UpdatePersonalBest(copy, 1, copy.checkpoint.score);
        foreach (var score in copy.pendingScores) UpdatePersonalBest(copy, score.level, score.score);
        foreach (var score in copy.rejectedScores) UpdatePersonalBest(copy, score.level, score.score);
        if (copy.personalBestScore != store.State.personalBestScore || copy.personalBestLevel != store.State.personalBestLevel)
            Commit(state => { state.personalBestScore = copy.personalBestScore; state.personalBestLevel = copy.personalBestLevel; });
    }

    private IEnumerator ReadRemote(Action<CloudSaveResponse> onRead)
    {
        using (var request = UnityWebRequest.Get(SaveUrl))
        {
            request.timeout = ServerConfig.RequestTimeoutSeconds;
            yield return request.SendWebRequest();
            if (request.result != UnityWebRequest.Result.Success)
            { NetworkError(request); onRead(null); yield break; }
            var response = Parse<CloudSaveResponse>(request.downloadHandler.text);
            // Unity can materialize an empty inline object for JSON null. Revision
            // zero is the API's explicit representation of a slot with no checkpoint.
            if (response != null && response.revision == 0) response.saveData = null;
            if (response == null || response.schemaVersion != 1 || response.revision < 0 ||
                response.revision == long.MaxValue ||
                (response.revision > 0 && !SaveValidation.IsValid(response.saveData)))
            {
                networkFailed = true;
                Report("Dữ liệu server không hợp lệ. Save local vẫn được giữ.");
                onRead(null);
                yield break;
            }
            onRead(response);
        }
    }

    private bool BackupLocal()
    {
        if (store.State.checkpoint == null) return true;
        string path = Path.Combine(ServerConfig.ProfileDirectory,
            "local-before-cloud-" + Guid.NewGuid().ToString("N") + ".json");
        if (AtomicJsonFile.TryWrite(path, store.State, out string error)) return true;
        Report("Không tạo được bản dự phòng local: " + error);
        return false;
    }

    private bool Commit(Action<LocalSaveState> change)
    {
        if (store.Commit(change, out string error)) return true;
        Report("Không ghi được file local: " + error);
        return false;
    }

    private void MigratePendingScore()
    {
        string key = "eternal_siege.pending_score.v1." + ServerConfig.ApiBaseUrl + "." + ServerConfig.PlayerId;
        if (!PlayerPrefs.HasKey(key)) return;
        var score = Parse<ScoreRequest>(PlayerPrefs.GetString(key));
        if (!SaveValidation.IsValid(score)) return;
        bool saved = store.State.completedRuns.Contains(score.runId) || Commit(state =>
        {
            state.pendingScores.Add(score);
            state.completedRuns.Add(score.runId);
        });
        if (saved) { PlayerPrefs.DeleteKey(key); PlayerPrefs.Save(); }
    }

    private static string ValidOperationId(string value) =>
        Guid.TryParse(value, out Guid id) && id != Guid.Empty ? id.ToString("D") : Guid.NewGuid().ToString("D");

    private static UnityWebRequest JsonRequest(string url, string method, string json)
    {
        var request = new UnityWebRequest(url, method);
        request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
        request.downloadHandler = new DownloadHandlerBuffer();
        request.SetRequestHeader("Content-Type", "application/json");
        request.timeout = ServerConfig.RequestTimeoutSeconds;
        return request;
    }

    private static T Parse<T>(string json) where T : class
    {
        try { return JsonUtility.FromJson<T>(json); }
        catch (Exception) { return null; }
    }

    private void NetworkError(UnityWebRequest request)
    {
        networkFailed = true;
        Report("Chưa kết nối được server (HTTP " + request.responseCode +
            "). Game dùng local; dữ liệu chờ sẽ tự gửi lại.");
    }

    private void Report(string message) { Status = message; Debug.Log("[Save] " + message); }
}
