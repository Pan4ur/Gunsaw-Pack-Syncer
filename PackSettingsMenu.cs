using BepInEx.Configuration;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace PackSync;

internal sealed class PackSettingsMenu
{
    private const int TitleScreen = 0;
    private static readonly Color PanelColor = new Color32(26, 26, 26, 255);
    private static readonly Color ButtonColor = new Color32(47, 47, 47, 255);
    private static readonly Color ActiveButtonColor = new Color32(91, 91, 91, 255);
    private static readonly Color FrameColor = new Color32(255, 255, 255, 72);
    private static readonly Color ActiveFrameColor = new Color32(170, 253, 255, 255);
    private static readonly Color MutedText = new Color32(202, 202, 202, 255);
    private static PackSettingsMenu? current;

    private readonly ConfigEntry<PackPolicy> policy;
    private readonly ConfigEntry<bool> shareMyPacks;
    private MainMenuManager? menu;
    private GameObject? root;
    private GameObject? modal;
    private TMP_FontAsset? font;
    private Button? opener;
    private Button? hostOnly;
    private Button? everyone;
    private Button? share;
    private Button? receiveOnly;

    internal PackSettingsMenu(Harmony harmony, ConfigEntry<PackPolicy> policy, ConfigEntry<bool> shareMyPacks)
    {
        this.policy = policy;
        this.shareMyPacks = shareMyPacks;
        var update = AccessTools.Method(typeof(MainMenuManager), "Update");
        harmony.Patch(update, prefix: new HarmonyMethod(AccessTools.Method(typeof(PackSettingsMenu), nameof(HandleMenuInput))));
        current = this;
    }

    private static bool HandleMenuInput(MainMenuManager __instance)
    {
        var settings = current;
        if (settings == null || settings.menu != __instance || settings.modal == null || !settings.modal.activeInHierarchy)
            return true;
        if (Input.GetKeyDown(KeyCode.Escape)) settings.Close();
        return false;
    }

    internal void Tick()
    {
        if (SceneManager.GetActiveScene().name != "LevelSelect" || SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
        {
            SetVisible(false);
            return;
        }

        if (root == null)
        {
            menu = Object.FindObjectOfType<MainMenuManager>();
            if (menu == null) return;
            Create(menu);
        }

        SetVisible(menu != null && menu.currentScreen == TitleScreen && GunsawMultiplayerPlugin.Instance?.visible != true);
    }

    private void SetVisible(bool visible)
    {
        if (root == null || root.activeSelf == visible) return;
        if (!visible && modal!.activeSelf) Close();
        root.SetActive(visible);
    }

    private void Create(MainMenuManager owner)
    {
        font = owner.startText != null ? owner.startText.font : TMP_Settings.defaultFontAsset;
        root = new GameObject("Pack Sync Menu", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
        var canvas = root.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 510;
        var scaler = root.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920, 1080);
        scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;

        opener = CreateButton(root.transform, "Pack settings", Vector2.zero, new Vector2(218, 54), Open);
        var corner = (RectTransform)opener.transform;
        corner.anchorMin = corner.anchorMax = corner.pivot = Vector2.zero;
        corner.anchoredPosition = new Vector2(32, 32);

        var shade = new GameObject("Pack Settings Dialog", typeof(RectTransform), typeof(Image));
        modal = shade;
        var backdrop = (RectTransform)shade.transform;
        backdrop.SetParent(root.transform, false);
        backdrop.anchorMin = Vector2.zero;
        backdrop.anchorMax = Vector2.one;
        backdrop.offsetMin = backdrop.offsetMax = Vector2.zero;
        shade.GetComponent<Image>().color = new Color(0, 0, 0, .66f);

        var panel = Rect(shade.transform, "Settings", Vector2.zero, new Vector2(660, 426));
        panel.gameObject.AddComponent<Image>().color = PanelColor;
        AddFrame(panel.gameObject);
        Label(panel, "Pack settings", new Vector2(0, 161), new Vector2(580, 56), 37, TextAlignmentOptions.Left);
        Label(panel, "When joining a lobby", new Vector2(0, 98), new Vector2(580, 34), 25, TextAlignmentOptions.Left);
        share = CreateButton(panel, "Share my packs", new Vector2(-148, 50), new Vector2(284, 54),
            () => { shareMyPacks.Value = true; Refresh(); });
        receiveOnly = CreateButton(panel, "Receive only", new Vector2(148, 50), new Vector2(284, 54),
            () => { shareMyPacks.Value = false; Refresh(); });
        Label(panel, "When hosting your next lobby", new Vector2(0, -22), new Vector2(580, 34), 25, TextAlignmentOptions.Left);
        hostOnly = CreateButton(panel, "Host packs only", new Vector2(-148, -70), new Vector2(284, 54),
            () => { policy.Value = PackPolicy.HostOnly; Refresh(); });
        everyone = CreateButton(panel, "All players packs", new Vector2(148, -70), new Vector2(284, 54),
            () => { policy.Value = PackPolicy.Everyone; Refresh(); });
        var close = CreateButton(panel, "Done", new Vector2(212, -151), new Vector2(156, 50), Close);
        Navigate(share, null, receiveOnly, null, hostOnly);
        Navigate(receiveOnly, share, null, null, everyone);
        Navigate(hostOnly, null, everyone, share, close);
        Navigate(everyone, hostOnly, null, receiveOnly, close);
        Navigate(close, null, null, everyone, null);
        modal.SetActive(false);
    }

    private void Open()
    {
        Refresh();
        modal!.SetActive(true);
        opener!.gameObject.SetActive(false);
        Focus(shareMyPacks.Value ? share : receiveOnly);
    }

    private void Close()
    {
        modal!.SetActive(false);
        opener!.gameObject.SetActive(true);
        Focus(opener);
    }

    private static void Focus(Button? button)
    {
        var events = EventSystem.current;
        if (events != null && button != null) events.SetSelectedGameObject(button.gameObject);
    }

    private void Refresh()
    {
        Highlight(share!, shareMyPacks.Value);
        Highlight(receiveOnly!, !shareMyPacks.Value);
        Highlight(hostOnly!, policy.Value == PackPolicy.HostOnly);
        Highlight(everyone!, policy.Value == PackPolicy.Everyone);
    }

    private static void Highlight(Button button, bool selected)
    {
        button.targetGraphic.color = selected ? ActiveButtonColor : ButtonColor;
        button.GetComponentInChildren<PackSettingsFrame>(true).color = selected ? ActiveFrameColor : FrameColor;
    }

    private static void AddFrame(GameObject target)
    {
        var frame = new GameObject("Frame", typeof(RectTransform), typeof(PackSettingsFrame)).GetComponent<PackSettingsFrame>();
        var rect = frame.rectTransform;
        rect.SetParent(target.transform, false);
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = -Vector2.one * PackSettingsFrame.Thickness;
        rect.offsetMax = Vector2.one * PackSettingsFrame.Thickness;
        frame.color = FrameColor;
        frame.raycastTarget = false;
    }

    private static RectTransform Rect(Transform parent, string name, Vector2 position, Vector2 size)
    {
        var rect = (RectTransform)new GameObject(name, typeof(RectTransform)).transform;
        rect.SetParent(parent, false);
        rect.anchoredPosition = position;
        rect.sizeDelta = size;
        return rect;
    }

    private void Label(Transform parent, string text, Vector2 position, Vector2 size, float fontSize, TextAlignmentOptions alignment)
    {
        var label = Rect(parent, text, position, size).gameObject.AddComponent<TextMeshProUGUI>();
        if (font != null) label.font = font;
        label.text = text;
        label.fontSize = fontSize;
        label.alignment = alignment;
        label.color = alignment == TextAlignmentOptions.Left && fontSize < 30 ? MutedText : Color.white;
        label.enableWordWrapping = false;
        label.raycastTarget = false;
    }

    private Button CreateButton(Transform parent, string text, Vector2 position, Vector2 size, Action click)
    {
        var rect = Rect(parent, text, position, size);
        var image = rect.gameObject.AddComponent<Image>();
        AddFrame(rect.gameObject);
        var button = rect.gameObject.AddComponent<Button>();
        button.targetGraphic = image;
        var colors = button.colors;
        colors.normalColor = Color.white;
        colors.highlightedColor = new Color32(202, 202, 202, 255);
        colors.selectedColor = new Color32(245, 245, 245, 255);
        colors.pressedColor = new Color32(140, 140, 140, 255);
        colors.colorMultiplier = 1f;
        button.colors = colors;
        Highlight(button, false);
        button.onClick.AddListener(() => click());
        Label(rect, text, Vector2.zero, size, 24, TextAlignmentOptions.Center);
        return button;
    }

    private static void Navigate(Button button, Button? left, Button? right, Button? up, Button? down)
    {
        button.navigation = new Navigation
        {
            mode = Navigation.Mode.Explicit,
            selectOnLeft = left,
            selectOnRight = right,
            selectOnUp = up,
            selectOnDown = down
        };
    }

    internal void Dispose()
    {
        if (root != null) Object.Destroy(root);
        if (current == this) current = null;
    }
}

internal sealed class PackSettingsFrame : MaskableGraphic
{
    internal const float Thickness = 3f;

    protected override void OnPopulateMesh(VertexHelper mesh)
    {
        mesh.Clear();
        var rect = GetPixelAdjustedRect();
        var width = Mathf.Min(Thickness, rect.width * .5f, rect.height * .5f);
        var tint = (Color32)color;

        mesh.AddVert(new Vector3(rect.xMin, rect.yMin), tint, Vector2.zero);
        mesh.AddVert(new Vector3(rect.xMin, rect.yMax), tint, Vector2.zero);
        mesh.AddVert(new Vector3(rect.xMax, rect.yMax), tint, Vector2.zero);
        mesh.AddVert(new Vector3(rect.xMax, rect.yMin), tint, Vector2.zero);
        mesh.AddVert(new Vector3(rect.xMin + width, rect.yMin + width), tint, Vector2.zero);
        mesh.AddVert(new Vector3(rect.xMin + width, rect.yMax - width), tint, Vector2.zero);
        mesh.AddVert(new Vector3(rect.xMax - width, rect.yMax - width), tint, Vector2.zero);
        mesh.AddVert(new Vector3(rect.xMax - width, rect.yMin + width), tint, Vector2.zero);

        for (var corner = 0; corner < 4; corner++)
        {
            var next = (corner + 1) % 4;
            mesh.AddTriangle(corner, next, next + 4);
            mesh.AddTriangle(corner, next + 4, corner + 4);
        }
    }
}