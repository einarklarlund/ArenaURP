using FishNet;
using UnityEngine;

[RequireComponent(typeof(Collider))]
public class TriggerHurt : MonoBehaviour
{
    [Header("Boxcast Settings")]
    [SerializeField] private int damage = 9999;

    private void OnTriggerEnter(Collider other)
    {
        // Hazard damage is server-authoritative; clients react via replication.
        if (!InstanceFinder.IsServerStarted) return;

        DamageInfo info = new()
        {
            Amount = damage,
            Attacker = null,
            HitPoint = other.transform.position,
            Type = DamageType.Environment
        };

        if (other.TryGetComponent<Pawn>(out var pawn))
        {
            GameEventStream.RecordTriggerHurt(pawn.ObjectId, damage, pawn.CurrentHealth.Value, other.transform.position);
            pawn.TakeDamage(info);
        }
        else if (other.TryGetComponent<IDamageable>(out var damageable))
            damageable.TakeDamage(info);
    }
}
