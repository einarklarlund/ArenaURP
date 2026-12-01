using UnityEditor;

/// <summary>
/// Inspector for <see cref="Weapon"/> that shows the Devil Daggers alt-fire fields only when
/// <see cref="Weapon.enableDevilDaggersAltFire"/> is checked. Hidden fields keep their serialized values.
/// A multi-selection with mixed values shows them all.
/// </summary>
[CustomEditor(typeof(Weapon))]
[CanEditMultipleObjects]
public class WeaponEditor : Editor
{
    private SerializedProperty _enableDevilDaggersAltFire;

    private void OnEnable()
    {
        _enableDevilDaggersAltFire = serializedObject.FindProperty(nameof(Weapon.enableDevilDaggersAltFire));
    }

    public override void OnInspectorGUI()
    {
        serializedObject.Update();

        bool showAltFire = _enableDevilDaggersAltFire.hasMultipleDifferentValues || _enableDevilDaggersAltFire.boolValue;

        SerializedProperty property = serializedObject.GetIterator();
        for (bool enterChildren = true; property.NextVisible(enterChildren); enterChildren = false)
        {
            if (!showAltFire && IsDevilDaggersAltFireField(property.name))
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
        nameof(Weapon.altFireFixedSpreadAngle) => true,
        nameof(Weapon.altFirePickupRepelForce) => true,
        nameof(Weapon.altFireProjectilePrefab) => true,
        _ => false,
    };
}
