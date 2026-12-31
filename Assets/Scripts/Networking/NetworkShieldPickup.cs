using System.Collections;
using Unity.Netcode;
using UnityEngine;

namespace NetworkTankArena.Networking  {
    [DisallowMultipleComponent]
    [RequireComponent(typeof(NetworkObject), typeof(Collider))]
    public sealed class NetworkShieldPickup : NetworkBehaviour {
        [SerializeField, Min(0.5f)] private float respawnDelay = 5f;
        [SerializeField] private float rotateSpeedDegrees = 45f;
        [SerializeField] private Renderer[] visuals;
        [SerializeField] private Collider triggerCollider;
        
        private readonly NetworkVariable<bool> _isAvailable = new NetworkVariable<bool>(
            true, 
            NetworkVariableReadPermission.Everyone, 
            NetworkVariableWritePermission.Server
        );
        
        private Coroutine _respawnCoroutine;
        
        private void Awake()
        {
            if (visuals == null || visuals.Length == 0)
                visuals = GetComponentsInChildren<Renderer>(true);
            if (triggerCollider == null)
                triggerCollider = GetComponent<Collider>();
            triggerCollider.isTrigger = true;
        }

        public override void OnNetworkSpawn()
        {
            if (IsServer)
                _isAvailable.Value = true;

            _isAvailable.OnValueChanged += OnAvailabilityChanged;
            ApplyAvailability(_isAvailable.Value);
        }

        public override void OnNetworkDespawn()
        {
            _isAvailable.OnValueChanged -= OnAvailabilityChanged;
            if (_respawnCoroutine != null)
            {
                StopCoroutine(_respawnCoroutine);
                _respawnCoroutine = null;
            }
        }

        private void Update() {
            if (_isAvailable.Value && rotateSpeedDegrees != 0f) {
                transform.Rotate(rotateSpeedDegrees * Time.deltaTime, 0f, 0f);
            }
        }

        private void OnTriggerEnter(Collider other) => TryCollect(other);

        // Lets a tank sitting on the spawn spot immediately grab the shield when it respawns.
        private void OnTriggerStay(Collider other) => TryCollect(other);

        private void TryCollect(Collider other)
        {
            if (!IsSpawned || !IsServer || !_isAvailable.Value || other == null)
                return;

            NetworkTankController tank = other.GetComponentInParent<NetworkTankController>();
            if (tank == null || !tank.TryGrantShield())
                return;

            _isAvailable.Value = false;
            Debug.Log($"[Server] Client {tank.OwnerClientId} picked up a shield.");

            if (_respawnCoroutine != null)
                StopCoroutine(_respawnCoroutine);
            _respawnCoroutine = StartCoroutine(RespawnRoutine());
        }

        private IEnumerator RespawnRoutine()
        {
            yield return new WaitForSeconds(respawnDelay);
            _respawnCoroutine = null;
            if (IsSpawned && IsServer)
                _isAvailable.Value = true;
        }

        private void OnAvailabilityChanged(bool previousValue, bool newValue)
        {
            ApplyAvailability(newValue);
        }

        private void ApplyAvailability(bool available)
        {
            if (visuals != null)
            {
                foreach (Renderer r in visuals)
                {
                    if (r != null)
                        r.enabled = available;
                }
            }

            if (triggerCollider != null)
                triggerCollider.enabled = available;
        }
    }
}
