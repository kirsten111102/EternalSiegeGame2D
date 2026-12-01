using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

public class LeaderboardUI : MonoBehaviour, IScrollHandler, IBeginDragHandler, IDragHandler, IEndDragHandler
{
    [SerializeField] private NetworkManager networkManager;
    [SerializeField] private Transform rowsContainer;
    [SerializeField] private LeaderboardRow rowPrefab;
    [SerializeField] private TMP_Text statusText;

    private readonly List<RectTransform> rows = new List<RectTransform>();
    private RectTransform viewport;
    private float rowHeight;
    private float spacing;
    private RectOffset padding;
    private float scrollOffset;
    private bool dragging;

    private void OnEnable()
    {
        if (networkManager == null || rowsContainer == null || rowPrefab == null)
        {
            Debug.LogError("Leaderboard UI references are missing.");
            return;
        }
        ConfigureExistingScoreArea();
        networkManager.LeaderboardLoaded += DisplayLeaderboard;
        networkManager.LeaderboardFailed += DisplayError;
        RefreshLeaderboard();
    }

    private void ConfigureExistingScoreArea()
    {
        viewport = rowsContainer as RectTransform;
        if (viewport == null) return;
        // Reuse the existing Score Panel as a clipped, scrollable region. No new
        // panels, buttons or hierarchy containers are created.
        var layout = rowsContainer.GetComponent<VerticalLayoutGroup>();
        padding = layout != null ? layout.padding : new RectOffset();
        spacing = layout != null ? layout.spacing : 0f;
        if (layout != null) layout.enabled = false;
        if (rowsContainer.GetComponent<RectMask2D>() == null)
            rowsContainer.gameObject.AddComponent<RectMask2D>();
        var prefabRect = rowPrefab.transform as RectTransform;
        rowHeight = prefabRect != null ? Mathf.Max(1f, prefabRect.rect.height) : 50f;
    }

    private void OnDisable()
    {
        dragging = false;
        if (networkManager == null) return;
        networkManager.LeaderboardLoaded -= DisplayLeaderboard;
        networkManager.LeaderboardFailed -= DisplayError;
    }

    public void RefreshLeaderboard()
    {
        if (networkManager == null) return;
        if (statusText != null) statusText.text = "Đang tải bảng xếp hạng...";
        networkManager.LoadLeaderboard();
    }

    private void DisplayLeaderboard(LeaderboardResponse response)
    {
        ClearRows();
        if (response == null || response.attempts == null)
        {
            DisplayError("Invalid response.");
            return;
        }
        for (int i = 0; i < response.attempts.Length; i++)
        {
            LeaderboardRow row = Instantiate(rowPrefab, rowsContainer);
            row.SetData(response.attempts[i].rank, response.attempts[i]);
            if (row.transform is RectTransform rect) rows.Add(rect);
        }
        ArrangeRows();
        if (statusText != null)
            statusText.text = networkManager.IsLocalOnly ? "Điểm của bạn trên máy" :
                (response.attempts.Length == 0 ? "Chưa có điểm trong database." : "Bảng xếp hạng từ server");
    }

    private void ClearRows()
    {
        rows.Clear();
        foreach (Transform child in rowsContainer)
        {
            child.gameObject.SetActive(false);
            Destroy(child.gameObject);
        }
    }

    private void ArrangeRows()
    {
        if (viewport == null || padding == null) return;
        float step = Mathf.Max(1f, rowHeight + spacing);
        float total = padding.top + padding.bottom + (rows.Count == 0 ? 0f : (rows.Count - 1) * step + rowHeight);
        scrollOffset = Mathf.Clamp(scrollOffset, 0f, Mathf.Max(0f, total - viewport.rect.height));
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            row.anchorMin = new Vector2(0f, 1f);
            row.anchorMax = new Vector2(1f, 1f);
            row.pivot = new Vector2(0.5f, 1f);
            row.sizeDelta = new Vector2(-padding.left - padding.right, rowHeight);
            row.anchoredPosition = new Vector2((padding.left - padding.right) * 0.5f,
                -padding.top - i * step + scrollOffset);
        }
    }

    public void OnScroll(PointerEventData data)
    {
        if (viewport == null || !RectTransformUtility.RectangleContainsScreenPoint(viewport, data.position, data.enterEventCamera)) return;
        scrollOffset -= data.scrollDelta.y * Mathf.Max(1f, rowHeight + spacing) * 2f;
        ArrangeRows();
    }

    public void OnBeginDrag(PointerEventData data)
    {
        dragging = viewport != null && RectTransformUtility.RectangleContainsScreenPoint(viewport, data.position, data.pressEventCamera);
    }

    public void OnDrag(PointerEventData data)
    {
        if (!dragging || viewport == null) return;
        if (RectTransformUtility.ScreenPointToLocalPointInRectangle(viewport, data.position, data.pressEventCamera, out Vector2 current) &&
            RectTransformUtility.ScreenPointToLocalPointInRectangle(viewport, data.position - data.delta, data.pressEventCamera, out Vector2 previous))
        {
            scrollOffset += current.y - previous.y;
            ArrangeRows();
        }
    }

    public void OnEndDrag(PointerEventData data) { dragging = false; }
    private void OnRectTransformDimensionsChange() { ArrangeRows(); }

    private void DisplayError(string error)
    {
        if (statusText != null) statusText.text = error;
        Debug.LogWarning(error);
    }
}
