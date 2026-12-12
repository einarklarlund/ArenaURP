using UnityEditor;

/// <summary>
/// Inspector for <see cref="Weapon"/> that shows conditional Devil Daggers feature fields only when their
/// corresponding enable toggles (<see cref="Weapon.enableDevilDaggersAltFire"/>,
/// <see cref="Weapon.enableDevilDaggersVfx"/>) are checked. Hidden fields keep their serialized values.
/// A multi-selection with mixed values shows them all.
/// </summary>
[CustomEditor(typeof(Weapon))]
[CanEditMultipleObjects]
public class WeaponEditor : Editor
{
    private SerializedProperty _enableDevilDaggersAltFire;
    private SerializedProperty _enableDevilDaggersMaterialEffects;

    private void OnEnable()
    {
        _enableDevilDaggersAltFire = serializedObject.FindProperty(nameof(Weapon.enableDevilDaggersAltFire));
        _enableDevilDaggersMaterialEffects = serializedObject.FindProperty(nameof(Weapon.enableDevilDaggersVfx));
    }

    public override void OnInspectorGUI()
    {
        serializedObject.Update();

        bool showAltFire = _enableDevilDaggersAltFire.hasMultipleDifferentValues || _enableDevilDaggersAltFire.boolValue;
        bool showMaterialEffects = _enableDevilDaggersMaterialEffects.hasMultipleDifferentValues || _enableDevilDaggersMaterialEffects.boolValue;

        SerializedProperty property = serializedObject.GetIterator();
        for (bool enterChildren = true; property.NextVisible(enterChildren); enterChildren = false)
        {
            if (!showAltFire && IsDevilDaggersAltFireField(property.name))
                continue;

            if (!showMaterialEffects && IsDevilDaggersMaterialEffectsField(property.name))
                continue;

            using (new EditorGUI.DisabledScope(property.propertyPath == "m_Script"))
                EditorGUILayout.PropertyField(property, true);
        }

        serializedObject.ApplyModifiedProperties();
    }

    private static bool IsDevilDaggersAltFireField(string propertyName) => propertyName switch
    {
        nameof(Weapon.altFireTapWindow) => true,
        nameof(Weapon.altFireCooldown) => true,
        nameof(Weapon.altFireProjectilesPerShot) => true,
        nameof(Weapon.altFireSpreadAngle) => true,
        nameof(Weapon.altFireInnerSpreadAngle) => true,
        nameof(Weapon.altFireInnerSpreadFraction) => true,
        nameof(Weapon.altFireFixedSpreadAngle) => true,
        nameof(Weapon.altFirePickupRepelForce) => true,
        nameof(Weapon.altFireProjectilePrefab) => true,
        nameof(Weapon.altFireChargeEffect) => true,
        _ => false,
    };

    private static bool IsDevilDaggersMaterialEffectsField(string propertyName) => propertyName switch
    {
        nameof(Weapon.pressBlendDuration) => true,
        nameof(Weapon.holdBlendDuration) => true,
        nameof(Weapon.releaseBlendDuration) => true,
        nameof(Weapon.shotFlashBlendDuration) => true,
        nameof(Weapon.materialEffectRenderer) => true,
        _ => false,
    };
}
