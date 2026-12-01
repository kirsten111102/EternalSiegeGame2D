using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace UnityEngine
{
    public class MonoBehaviour
    {
        public GameObject gameObject = new GameObject("stub");
        public bool isActiveAndEnabled = true;
        protected static T FindFirstObjectByType<T>() where T : class => TestScene.Objects.TryGetValue(typeof(T), out var value) ? (T)value : null;
        protected static void Destroy(object value) { }
        protected static void DontDestroyOnLoad(object value) { }
        protected object StartCoroutine(IEnumerator iterator) { Runner.Run(iterator); return null; }
        protected void StopAllCoroutines() { }
    }
    public class GameObject
    {
        public GameObject(string name) { }
        public T AddComponent<T>() where T : new()
        {
            var value = new T();
            if (value is MonoBehaviour mb) mb.gameObject = this;
            typeof(T).GetMethod("Awake", BindingFlags.NonPublic | BindingFlags.Instance)?.Invoke(value, null);
            return value;
        }
    }
    public enum RuntimeInitializeLoadType { SubsystemRegistration, BeforeSceneLoad }
    public class RuntimeInitializeOnLoadMethodAttribute : Attribute
    { public RuntimeInitializeOnLoadMethodAttribute(RuntimeInitializeLoadType type) { } }
    public class WaitForSecondsRealtime { public WaitForSecondsRealtime(float seconds) { } }
    public static class Time { public static float unscaledTime; }
    public static class Mathf { public static float Min(float a, float b) => Math.Min(a,b); }
    public static class Debug
    {
        public static void Log(object value) { }
        public static void LogWarning(object value) { }
    }
    public static class JsonUtility
    {
        public static readonly JsonSerializerOptions Options = CreateOptions();
        private static JsonSerializerOptions CreateOptions()
        {
            var resolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver();
            resolver.Modifiers.Add(info => { for (int i = info.Properties.Count - 1; i >= 0; i--) if (info.Properties[i].AttributeProvider is PropertyInfo) info.Properties.RemoveAt(i); });
            return new JsonSerializerOptions { IncludeFields = true, TypeInfoResolver = resolver };
        }
        public static string ToJson(object value, bool pretty = false) => JsonSerializer.Serialize(value, value.GetType(), Options);
        public static T FromJson<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
    }
    public static class PlayerPrefs
    {
        public static readonly Dictionary<string,string> Values = new();
        public static bool HasKey(string key) => Values.ContainsKey(key);
        public static string GetString(string key) => Values[key];
        public static void SetString(string key, string value) => Values[key] = value;
        public static void DeleteKey(string key) => Values.Remove(key);
        public static void Save() { }
    }
}
namespace UnityEngine.Networking
{
    public class UploadHandlerRaw { public byte[] data; public UploadHandlerRaw(byte[] bytes) { data=bytes; } }
    public class DownloadHandlerBuffer { public string text; }
    public class UnityWebRequest : IDisposable
    {
        public enum Result { Success, ConnectionError, ProtocolError, DataProcessingError }
        public string url, method, error;
        public long responseCode;
        public int timeout;
        public Result result;
        public UploadHandlerRaw uploadHandler;
        public DownloadHandlerBuffer downloadHandler;
        public static Func<UnityWebRequest,(int Code,string Body)> Handler;
        public string Body => uploadHandler == null ? "" : Encoding.UTF8.GetString(uploadHandler.data);
        public UnityWebRequest(string address,string verb) { url=address; method=verb; }
        public static UnityWebRequest Get(string url) => new(url,"GET") { downloadHandler=new() };
        public void SetRequestHeader(string name,string value) { }
        public object SendWebRequest()
        {
            var response=Handler(this);
            responseCode=response.Code;
            downloadHandler ??= new();
            downloadHandler.text=response.Body;
            result=response.Code == 0 ? Result.ConnectionError : response.Code < 400 ? Result.Success : Result.ProtocolError;
            error=result==Result.Success ? null : "simulated failure";
            return null;
        }
        public void Dispose() { }
    }
}
public static class TestScene { public static readonly Dictionary<Type,object> Objects = new(); }
public class GameScore { public int Score; }
public class GameXP { public int CurrentLevel = 1; }
public static class ServerConfig
{
    public static string ProfileDirectory;
    public static string ApiBaseUrl => "http://test/api";
    public static long PlayerId => 10;
    public static string DisplayName => "Player 10";
    public static int RequestTimeoutSeconds => 5;
}
public static class Runner
{
    public static void Run(IEnumerator iterator)
    {
        int safety=0;
        while(iterator.MoveNext())
        {
            if (++safety>1000) throw new Exception("Coroutine did not terminate");
            if(iterator.Current is IEnumerator nested) Run(nested);
        }
    }
    public static void Sync(CloudSaveClient client) => Run((IEnumerator)typeof(CloudSaveClient)
        .GetMethod("SyncOnce",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(client,null));
    public static void Reset() => typeof(CloudSaveClient).GetMethod("ResetStatics",BindingFlags.NonPublic|BindingFlags.Static).Invoke(null,null);
}

