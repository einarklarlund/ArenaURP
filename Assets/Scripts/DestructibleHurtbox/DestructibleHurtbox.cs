using FishNet.CodeGenerating;
using FishNet.Object;
using FishNet.Object.Synchronizing;
using UnityEngine;

/// <summary>
/// A shootable hurtbox with health that dies and drops one or more <see cref="Pickup"/>s.
/// Supports both local client-predicted drops (e.g. experience capsules) and server-spawned networked drops
/// (e.g. contested powerups), as well as an optional inner hurtbox collider inside a protective outer shell.
/// </summary>
public class DestructibleHurtbox : NetworkBehaviour
{
    [Header("Health")]
    [AllowMutableSyncType]
    public SyncVar<int> CurrentHealth = new(4, new SyncTypeSettings(WritePermission.ServerOnly));

    [Header("Hurtbox")]
    [Tooltip("Specific collider that receives damage. When set, other colliders on this object or its children " +
             "(such as a protective outer shell) block shots without dealing damage. When unset, any collider counts.")]
    [SerializeField] private Collider hurtboxCollider;

    [Header("Drops")]
    public int numberOfDrops = 15;
    [Tooltip("Pickup prefab dropped on death. Instantiated locally when Networked Drop is false, or spawned by the server when true.")]
    public Pickup drop;
    [Tooltip("When true, the server spawns the drop over the network on authoritative death. " +
             "When false, each client instantiates local copies on predicted death.")]
    [SerializeField] private bool networkedDrop = false;
    [Tooltip("Optional point where drops spawn. Defaults to the hurtbox collider's center or this transform's position.")]
    [SerializeField] private Transform dropOrigin;
    public float dropLaunchSpeed = 15f;

    [Header("VFX Objects")]
    [SerializeField] private MeshRenderer bodyRenderer;
    [SerializeField] private GameObject damageVfx;
    [SerializeField] private GameObject deathVfx;

    [Header("Color effects")]
    [Tooltip("The color that the body's material changes to when damaged.")]
    [SerializeField] private Color damagedColor = Color.red;

    [Tooltip("The default albedo value of the body's material.")]
    [SerializeField] private Color defaultAlbedo = Color.white;

    [Tooltip("The default emission value of the body's material.")]
    [SerializeField] private Color defaultEmission = Color.black;

    [Tooltip("The amount of time before the body renderer returns to its original color.")]
    [SerializeField] private float damageColorDuration = 0.75f;

    // State for color changing
    private float? _damageDealtTime;

    // Guards against spawning drops twice when more hits land before the server's despawn arrives.
    private bool _dropsSpawned;

    // This peer's guess at the health: the synced health less the hits seen here that the server hasn't
    // reported yet. A shooter's own hits land well before the synced health counts them.
    private int _predictedHealth;

    /// <summary>True when <paramref name="hitCollider"/> is the vulnerable hurtbox rather than an outer shell.</summary>
    public bool IsHurtboxCollider(Collider hitCollider) =>
        hurtboxCollider == null || hitCollider == hurtboxCollider;

    public override void OnStartClient()
    {
        base.OnStartClient();
        _dropsSpawned = false; // objects may be pooled
        _predictedHealth = int.MaxValue;
    }

    public override void ResetState(bool asServer)
    {
        base.ResetState(asServer);
        _dropsSpawned = false;
        _predictedHealth = int.MaxValue;
        ResetDamageColor();
    }

    // ----------------------- API - DAMAGE -----------------------

    public void TakeDamage(DamageInfo damageInfo)
    {
        if (CurrentHealth.Value <= 0) return;

        // Play VFX (and local predicted drops) client-side
        if (IsClientInitialized)
        {
            PlayVfx(damageVfx, damageInfo.HitPoint, damageInfo.Direction);
            _damageDealtTime = Time.time;

            // Both values have already taken off every hit they know of, so the lower one is the closer
            // guess, and a hit the synced health has caught up on isn't counted twice.
            _predictedHealth = Mathf.Min(_predictedHealth, CurrentHealth.Value) - damageInfo.Amount;
            if (_predictedHealth <= 0 && !_dropsSpawned)
            {
                PlayVfx(deathVfx, damageInfo.HitPoint, damageInfo.Direction);
                if (!networkedDrop)
                    SpawnLocalDrops();
                else
                    _dropsSpawned = true;
            }
        }

        // Track state server-side
        if (IsServerInitialized)
        {
            if (damageInfo.Amount > 0)
                CurrentHealth.Value = Mathf.Max(0, CurrentHealth.Value - damageInfo.Amount);

            if (CurrentHealth.Value <= 0)
            {
                if (networkedDrop)
                    ServerSpawnDrops();
                Despawn(DespawnType.Pool);
            }
        }
    }

    // ----------------------- TICK -----------------------

    private void Update()
    {
        if (_damageDealtTime != null)
        {
            if (Time.time - _damageDealtTime.Value <= damageColorDuration)
                ApplyDamageColor();
            else
                ResetDamageColor();
        }
    }

    // ----------------------- SPAWNING -----------------------

    private Vector3 DropSpawnPosition()
    {
        if (dropOrigin != null)
            return dropOrigin.position;
        if (hurtboxCollider != null)
            return hurtboxCollider.bounds.center;
        return transform.position;
    }

    private static Vector3 RandomLaunchDirection() => new Vector3(
        Random.Range(-1f, 1f),
        Random.Range(0.5f, 1f),
        Random.Range(-1f, 1f)
    ).normalized;

    /// <summary>
    /// Local drops: nobody is given the drops; each client's copies go to whoever comes near them,
    /// and apply effects only on that player's own client.
    /// </summary>
    private void SpawnLocalDrops()
    {
        _dropsSpawned = true;
        if (drop == null) return;

        Vector3 origin = DropSpawnPosition();
        for (int i = 0; i < numberOfDrops; i++)
        {
            Vector3 direction = RandomLaunchDirection();
            Pickup instance = Instantiate(drop, origin, Quaternion.LookRotation(direction));
            instance.Launch(null, dropLaunchSpeed * direction);
        }
    }

    /// <summary>Server-authoritative drops: spawned over the network so every peer competes for the same object.</summary>
    [Server]
    private void ServerSpawnDrops()
    {
        if (drop == null) return;

        Vector3 origin = DropSpawnPosition();
        for (int i = 0; i < numberOfDrops; i++)
        {
            Vector3 direction = RandomLaunchDirection();
            Pickup instance = Instantiate(drop, origin, Quaternion.LookRotation(direction));
            Spawn(instance.gameObject);
            if (dropLaunchSpeed > 0f)
                instance.Launch(null, dropLaunchSpeed * direction);
        }
    }

    // ----------------------- VFX -----------------------

    private void ApplyDamageColor()
    {
        if (_damageDealtTime == null || bodyRenderer == null)
            return;

        float elapsedTimeSinceDamage = Time.time - _damageDealtTime.Value;
        float damageColorLerpFactor = damageColorDuration > 0f ? elapsedTimeSinceDamage / damageColorDuration : 1f;

        Color damageAlbedo = Color.Lerp(damagedColor, defaultAlbedo, damageColorLerpFactor);
        Color damageEmission = Color.Lerp(damagedColor, defaultEmission, damageColorLerpFactor);

        SetBodyColors(damageAlbedo, damageEmission);
    }

    private void ResetDamageColor()
    {
        if (bodyRenderer != null)
            SetBodyColors(defaultAlbedo, defaultEmission);
        _damageDealtTime = null;
    }

    private void SetBodyColors(Color albedo, Color emission)
    {
        bodyRenderer.material.SetColor("_BaseColor", albedo);
        if (bodyRenderer.material.HasColor("_Emission"))
            bodyRenderer.material.SetColor("_Emission", emission);
        else
            bodyRenderer.material.SetColor("_EmissionColor", emission);
    }

    private void PlayVfx(GameObject prefab, Vector3 atPoint, Vector3 inDirection)
    {
        if (prefab == null)
            return;

        Quaternion rotation = inDirection.sqrMagnitude > 0.0001f
            ? Quaternion.LookRotation(inDirection)
            : Quaternion.identity;
        Instantiate(prefab, atPoint, rotation);
    }
}
