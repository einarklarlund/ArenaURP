using UnityEngine;

/// <summary>Chests of one <see cref="Chest.Kind"/> drop more when the player opens them.</summary>
[CreateAssetMenu(menuName = "Arena/Upgrades/Chest Bounty")]
public sealed class ChestBountyUpgrade : Upgrade
{
    [Tooltip("The kind of chest this bounty applies to.")]
    [SerializeField] private Chest.Kind kind;
    [Tooltip("Added to the drop count multiplier per stack: 1 is +100% of the base count.")]
    [SerializeField] private float bonus = 1f;

    // Runs where the chest drops: the opener's client for supply chests, the server for weapon chests.
    public override void ApplyTo(Chest chest)
    {
        if (chest.kind == kind)
            chest.DropMultiplier += bonus;
    }
}
