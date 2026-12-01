using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

[Serializable]
public class LocalSaveState
{
    public int version = 1;
    public long serverRevision = -1; // -1: this installation has never read the cloud slot.
    public string saveId;
    // Unity inline serialization cannot reliably preserve null custom classes.
    // Store optional payloads as JSON strings; empty means absent on every backend.
    public string checkpointJson;
    public SaveData checkpoint
    {
        get => string.IsNullOrEmpty(checkpointJson) ? null : JsonUtility.FromJson<SaveData>(checkpointJson);
        set => checkpointJson = value == null ? "" : JsonUtility.ToJson(value);
    }
    public bool dirty;
    public bool conflict;
    public string uploadJson;
    public CloudSaveRequest upload // Persist the EXACT request until acknowledged.
    {
        get => string.IsNullOrEmpty(uploadJson) ? null : JsonUtility.FromJson<CloudSaveRequest>(uploadJson);
        set => uploadJson = value == null ? "" : JsonUtility.ToJson(value);
    }
    public List<ScoreRequest> pendingScores = new List<ScoreRequest>();
    public List<ScoreRequest> rejectedScores = new List<ScoreRequest>();
    public List<string> completedRuns = new List<string>();
    public int personalBestScore;
    public int personalBestLevel;
    public string playerName;
}

// File I/O and state transactions are separate from coroutines so an HTTP failure
// can never prevent a local save. Call Commit only on Unity's main thread.
public sealed class LocalSaveStore
{
    public LocalSaveState State { get; private set; }
    public string Path { get; }
    public string ReadWarning { get; }
    public bool HasCheckpoint => SaveValidation.IsValid(State.checkpoint) &&
        !State.completedRuns.Contains(State.checkpoint.runId);

    public LocalSaveStore(string path)
    {
        Path = path;
        if (AtomicJsonFile.TryRead(path, IsValid, out LocalSaveState state)) State = state;
        else
        {
            State = new LocalSaveState();
            if (File.Exists(path) || File.Exists(path + ".bak"))
                ReadWarning = "Không đọc được save local hoặc bản dự phòng. Các file cũ vẫn được giữ lại.";
        }
    }

    public bool Commit(Action<LocalSaveState> change, out string error)
    {
        LocalSaveState next = Clone(State);
        change(next);
        if (!IsValid(next)) { error = "Dữ liệu lưu không hợp lệ."; return false; }
        if (!AtomicJsonFile.TryWrite(Path, next, out error)) return false;
        State = next;
        return true;
    }

    public static T Clone<T>(T value) => JsonUtility.FromJson<T>(JsonUtility.ToJson(value));

    private static bool IsValid(LocalSaveState value)
    {
        if (value == null || value.version != 1 || value.serverRevision < -1 ||
            value.personalBestScore < 0 || value.personalBestLevel < 0 || value.personalBestLevel > 99 ||
            value.pendingScores == null || value.rejectedScores == null || value.completedRuns == null)
            return false;
        if (value.checkpoint != null && (!SaveValidation.IsValid(value.checkpoint) ||
            !Guid.TryParse(value.saveId, out _))) return false;
        if (value.dirty && value.checkpoint == null) return false;
        if (value.upload != null && (value.upload.expectedRevision < 0 ||
            !Guid.TryParse(value.upload.operationId, out _) ||
            !SaveValidation.IsValid(value.upload.saveData))) return false;
        foreach (var score in value.pendingScores)
            if (!SaveValidation.IsValid(score)) return false;
        foreach (var score in value.rejectedScores)
            if (!SaveValidation.IsValid(score)) return false;
        return true;
    }
}

public static class SaveValidation
{
    private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    private static bool Nonnegative(float value) => Finite(value) && value >= 0;

    public static bool IsValid(SaveData data)
    {
        if (data == null || !Guid.TryParseExact(data.runId, "D", out Guid run) || run == Guid.Empty ||
            !Finite(data.playerX) || !Finite(data.playerY) || !Nonnegative(data.health) ||
            data.deathCount < 0 || !Nonnegative(data.respawnSecondsRemaining) || data.score < 0 ||
            data.nextWaveNumber < 1 || data.nextWaveNumber > 71 || data.totalXPHundredths < 0 ||
            data.bonusXPPercent < 0 || !Finite(data.coreHealth) || data.coreHealth <= 0 ||
            data.turrets == null || data.turrets.Length > 128) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turret in data.turrets)
        {
            if (turret == null || string.IsNullOrWhiteSpace(turret.turretId) ||
                !ids.Add(turret.turretId) || !Nonnegative(turret.currentHealth) ||
                !Nonnegative(turret.damagePerTick) || !Finite(turret.attackRange) ||
                turret.attackRange <= 0 || !Nonnegative(turret.attackSpeedPoints)) return false;
        }
        return true;
    }

    public static bool IsValid(ScoreRequest score) => score != null && score.playerId > 0 &&
        Guid.TryParseExact(score.runId, "D", out Guid run) && run != Guid.Empty &&
        score.level >= 1 && score.level <= 99 && score.score >= 0;
}

public static class AtomicJsonFile
{
    [Serializable]
    private class Envelope
    {
        public int format = 1;
        public string payload;
        public string checksum;
    }

    // A checksum detects accidental corruption; it is NOT anti-cheat protection.
    public static string Hash(string text)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text)))
                .Replace("-", "").ToLowerInvariant();
    }

    public static bool TryRead<T>(string path, Func<T, bool> validate, out T value) where T : class
    {
        if (ReadOne(path, validate, out value)) return true;
        if (!ReadOne(path + ".bak", validate, out value)) return false;
        // Repair the primary before the next write, so a corrupt primary cannot
        // replace the good backup. The backup remains valid if repair is interrupted.
        try { File.Copy(path + ".bak", path, true); }
        catch (Exception exception) { Debug.LogWarning("Save backup recovery: " + exception.Message); }
        return true;
    }

    private static bool ReadOne<T>(string path, Func<T, bool> validate, out T value) where T : class
    {
        value = null;
        try
        {
            if (!File.Exists(path)) return false;
            var envelope = JsonUtility.FromJson<Envelope>(File.ReadAllText(path));
            if (envelope == null || envelope.format != 1 || string.IsNullOrEmpty(envelope.payload) ||
                envelope.checksum != Hash(envelope.payload)) return false;
            value = JsonUtility.FromJson<T>(envelope.payload);
            return value != null && validate(value);
        }
        catch (Exception) { value = null; return false; }
    }

    public static bool TryWrite<T>(string path, T value, out string error)
    {
        error = null;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            string payload = JsonUtility.ToJson(value);
            string json = JsonUtility.ToJson(new Envelope { payload = payload, checksum = Hash(payload) }, true);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            string temporary = path + ".tmp";
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes, 0, bytes.Length);
                file.Flush(true);
            }
            if (!File.Exists(path)) File.Move(temporary, path);
            else
            {
                // Do not replace the good .bak with a corrupt primary if recovery
                // could not repair it (for example after a transient sharing error).
                string backup = HasValidEnvelope(path) ? path + ".bak" :
                    path + ".corrupt-" + Guid.NewGuid().ToString("N");
                try { File.Replace(temporary, path, backup); }
                catch (PlatformNotSupportedException)
                {
                    File.Copy(path, backup, true);
                    File.Delete(path);
                    File.Move(temporary, path);
                }
            }
            return true;
        }
        catch (Exception exception) { error = exception.Message; return false; }
    }

    private static bool HasValidEnvelope(string path)
    {
        try
        {
            var envelope = JsonUtility.FromJson<Envelope>(File.ReadAllText(path));
            return envelope != null && envelope.format == 1 && !string.IsNullOrEmpty(envelope.payload) &&
                envelope.checksum == Hash(envelope.payload);
        }
        catch (Exception) { return false; }
    }
}
