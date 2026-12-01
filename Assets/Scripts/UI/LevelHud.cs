using TMPro;
using UnityEngine;

/// <summary>
/// The level display and the "Level up!" panel at the bottom of the screen. Lives under MainView, so it
/// shows only while the local player is alive.
/// </summary>
public sealed class LevelHud : MonoBehaviour
{
    [SerializeField] private TMP_Text levelText;
    [Tooltip("\"Level up!\" plus the offer. Shown while there is an upgrade to pick.")]
    [SerializeField] private GameObject levelUpPanel;

    private void OnEnable()
    {
        NetworkUIEvents.OnGameModeChanged += HandleGameModeChanged;
        NetworkUIEvents.OnLocalExperienceChanged += RefreshLevel;
        NetworkUIEvents.OnLocalUpgradeOfferChanged += RefreshPanel;

        ApplyModeVisibility();
        NetworkPlayer player = NetworkPlayer.LocalInstance;
        RefreshLevel(player != null ? player.Experience : 0);
        RefreshPanel();
    }

    private void OnDisable()
    {
        NetworkUIEvents.OnGameModeChanged -= HandleGameModeChanged;
        NetworkUIEvents.OnLocalExperienceChanged -= RefreshLevel;
        NetworkUIEvents.OnLocalUpgradeOfferChanged -= RefreshPanel;
    }

    private void HandleGameModeChanged(GameMode mode)
    {
        ApplyModeVisibility();
        RefreshPanel();
    }

    private void ApplyModeVisibility()
    {
        bool show = MatchManager.Instance == null || MatchManager.Instance.ShowsProgressionHud;
        if (levelText != null)
            levelText.gameObject.SetActive(show);
        if (!show && levelUpPanel != null)
            levelUpPanel.SetActive(false);
    }

    private void RefreshLevel(int experience)
    {
        if (MatchManager.Instance != null && !MatchManager.Instance.ShowsProgressionHud)
            return;

        int level = Levels.ForExperience(experience);
        levelText.text = $"LV {level}  {experience}/{Levels.Threshold(level + 1)}";
    }

    private void RefreshPanel()
    {
        if (MatchManager.Instance != null && !MatchManager.Instance.ShowsProgressionHud)
        {
            levelUpPanel.SetActive(false);
            return;
        }

        NetworkPlayer player = NetworkPlayer.LocalInstance;
        bool picking = player != null && player.UpgradePicksPending.Value > 0 && player.UpgradeOffer.Value.x >= 0;
        levelUpPanel.SetActive(picking);
    }
}
