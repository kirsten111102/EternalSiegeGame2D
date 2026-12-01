using System;
using System.IO;
using UnityEngine;

// Editable in a built game: persistentDataPath/server-config.json.
// PlayerId is the existing database player ID, NOT authentication.
public static class ServerConfig
{
    [Serializable]
    private class Settings
    {
        public string apiBaseUrl = "http://localhost:9999/api";
        public long playerId = 10;
        public string displayName;
        public int requestTimeoutSeconds = 5;
    }
    private static Settings settings;
    private static Settings Current
    {
        get
        {
            if (settings != null) return settings;
            settings = new Settings();
            string path = Path.Combine(Application.persistentDataPath, "server-config.json");
            try
            {
                if (File.Exists(path))
                {
                    var loaded = JsonUtility.FromJson<Settings>(File.ReadAllText(path));
                    if (loaded != null && loaded.playerId > 0 &&
                        Uri.TryCreate(loaded.apiBaseUrl, UriKind.Absolute, out Uri uri) &&
                        (uri.Scheme == "http" || uri.Scheme == "https")) settings = loaded;
                    else Debug.LogWarning("Invalid server-config.json; using local development defaults.");
                }
                else
                {
                    Directory.CreateDirectory(Application.persistentDataPath);
                    File.WriteAllText(path, JsonUtility.ToJson(settings, true));
                }
            }
            catch (Exception exception) { Debug.LogWarning("Server configuration: " + exception.Message); }
            settings.apiBaseUrl = settings.apiBaseUrl.TrimEnd('/');
            settings.requestTimeoutSeconds = Mathf.Clamp(settings.requestTimeoutSeconds, 2, 30);
            return settings;
        }
    }
    public static string ApiBaseUrl => Current.apiBaseUrl;
    public static long PlayerId => Current.playerId;
    public static string DisplayName => string.IsNullOrWhiteSpace(Current.displayName)
        ? "Player " + PlayerId : Current.displayName.Trim();
    public static int RequestTimeoutSeconds => Current.requestTimeoutSeconds;
    // Separate save/outbox/personal record by server AND player; changing config cannot upload
    // one player's old checkpoint or scores to a different account or server.
    public static string ProfileDirectory => Path.Combine(Application.persistentDataPath,
        "profiles", AtomicJsonFile.Hash(ApiBaseUrl + "|" + PlayerId).Substring(0, 24));

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void Reset() { settings = null; }
}
