using System;
using UnityEngine;

// Keep existing scene references and button bindings to this component.
// Network requests run on a separate persistent object, surviving scene changes.
public class SaveSystem : MonoBehaviour
{
    public void SaveGame(SaveData data, int level = 1) => CloudSaveClient.Instance.SaveGame(data, level);
    public void LoadGame(Action<SaveData> onLoaded) => CloudSaveClient.Instance.LoadGame(onLoaded);
    public void LoadLocalGame(Action<SaveData> onLoaded) => CloudSaveClient.Instance.LoadLocalGame(onLoaded);
    public void LoadCloudGame(Action<SaveData> onLoaded) => CloudSaveClient.Instance.LoadCloudGame(onLoaded);
    public bool HasSaveFile() => CloudSaveClient.Instance.HasLocalSave;
    public void RetryPendingScore() => CloudSaveClient.Instance.RetryPendingScore();
}
