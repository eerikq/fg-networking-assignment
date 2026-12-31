using System.Collections;
using System.Collections.Generic;
using NetworkTankArena.Combat;
using NetworkTankArena.Tanks;
using Unity.Netcode;
using Unity.Netcode.Components;
using UnityEngine;

namespace NetworkTankArena.Networking
{
    [DisallowMultipleComponent]
    [RequireComponent(typeof(NetworkObject), typeof(NetworkTransform), typeof(TankSimulation))]
    public sealed class NetworkTankController : NetworkBehaviour, IDamageable {
        internal static readonly List<NetworkTankController> ActiveTanks = new List<NetworkTankController>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetActiveTanks() => ActiveTanks.Clear();

        [Header("Input")]
        [SerializeField, Range(1f, 60f)] private float inputSendRate = 20f;
        [SerializeField, Min(0.1f)] private float inputTimeoutSeconds = 0.5f;

        [Header("Turret Replication")]
        [SerializeField] private bool smoothTurretYaw = true;
        [SerializeField, Range(1f, 30f)] private float turretSmoothSpeed = 12f;
        [SerializeField, Range(0f, 5f)] private float turretYawDeadbandDegrees = 0.25f;

        [Header("Shield & Respawn")]
        [SerializeField] private GameObject shieldVisual;
        [SerializeField, Min(0.5f)] private float respawnDelay = 3f;
        [SerializeField] private bool useTeleportOnRespawn = true;

        private readonly NetworkVariable<bool> _ready = new NetworkVariable<bool>(
            false,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server
        );
        private readonly NetworkVariable<float> _turretYaw = new NetworkVariable<float>(
            0f,
            NetworkVariableReadPermission.Everyone, 
            NetworkVariableWritePermission.Server
        );
        private readonly NetworkVariable<bool> _hasShield = new NetworkVariable<bool>(
            false,
            NetworkVariableReadPermission.Everyone, 
            NetworkVariableWritePermission.Server
        );
        private readonly NetworkVariable<bool> _isDead = new NetworkVariable<bool>(
            false,
            NetworkVariableReadPermission.Everyone, 
            NetworkVariableWritePermission.Server
        );
        private readonly NetworkVariable<int> _score = new NetworkVariable<int>(
            0,
            NetworkVariableReadPermission.Everyone, 
            NetworkVariableWritePermission.Server
        );
        
        private readonly ServerTankIntent _serverIntent = new ServerTankIntent();
        private readonly ServerFireRequest _serverFire = new ServerFireRequest();
        private readonly HashSet<NetworkProjectile> _projectiles = new HashSet<NetworkProjectile>();
        private readonly List<Renderer> _tankRenderers = new List<Renderer>();
        private readonly List<Collider> _tankColliders = new List<Collider>();
        
        private TankSimulation _tank;
        private TankWeapon _weapon;
        private NetworkTransform _networkTransform;
        private LocalNetworkSession _localSession;
        private TankControlIntent _localIntent;
        private Coroutine _respawnCoroutine;
        private Vector3 _spawnPosition;
        private Quaternion _spawnRotation;
        private float _displayedTurretYaw;
        private ulong _sequence;
        private ulong _fireSequence;
        private double _nextSendTime;

        public bool IsReady => _ready.Value;
        public bool HasShield => _hasShield.Value;
        public bool IsDead => _isDead.Value;
        public int Score => _score.Value;
        public bool CanReadLocalInput => IsSpawned && IsClient && IsOwner && isActiveAndEnabled;

        private void Awake()
        {
            _tank = GetComponent<TankSimulation>();
            _weapon = GetComponent<TankWeapon>();
            _networkTransform = GetComponent<NetworkTransform>();
            CacheTankComponents();
            
            // No weapon gameplay before spawn, or on a client copy.
            if (_weapon != null) {
                _weapon.enabled = false;
            }
            if (shieldVisual != null) {
                shieldVisual.SetActive(false);
            }
        }
        
        private void CacheTankComponents() {
            _tankRenderers.Clear();
            _tankColliders.Clear();

            foreach (Renderer r in GetComponentsInChildren<Renderer>(true)) {
                if (!r.enabled || IsInsideShieldVisual(r.transform)) {
                    continue;
                }
                
                _tankRenderers.Add(r);
            }

            foreach (Collider c in GetComponentsInChildren<Collider>(true)) {
                if (!c.enabled || IsInsideShieldVisual(c.transform)) {
                    continue;
                }
                
                _tankColliders.Add(c);
            }
        }
        
        private bool IsInsideShieldVisual(Transform candidate) => shieldVisual != null && (candidate == shieldVisual.transform || candidate.IsChildOf(shieldVisual.transform));


        public override void OnNetworkSpawn() {
            if (!ActiveTanks.Contains(this)) {
                ActiveTanks.Add(this);
            }

            ResetIntent();
            ResetFireStream();
            
            if (IsServer) {
                // NGO instantiates the active prefab before applying the approval pose. Flush that
                // pose to the CharacterController before the first Move can restore its cached origin.
                Physics.SyncTransforms();
                _turretYaw.Value = transform.eulerAngles.y;
                _spawnPosition = transform.position;
                _spawnRotation = transform.rotation;
                _hasShield.Value = false;
                _isDead.Value = false;
                _score.Value = 0;

                if (_weapon != null)  {
                    _weapon.ResetCooldown();
                    _weapon.enabled = isActiveAndEnabled;
                    
                    if (!NetworkProjectile.IsValidPrefab(_weapon.ProjectilePrefab, NetworkManager))  {
                        _weapon.enabled = false;
                        Debug.LogError("Assign a registered server-authoritative NetworkProjectile prefab to the network tank weapon. See docs/NETWORK_COMBAT.md.", this);
                    }
                }
            }
            
            _tank.ApplyReplicatedTurretYaw(_turretYaw.Value);
            _turretYaw.OnValueChanged += OnTurretYawChanged;
            _displayedTurretYaw = _turretYaw.Value;
            _hasShield.OnValueChanged += OnShieldChanged;
            _isDead.OnValueChanged += OnDeadChanged;
            ApplyVisualAndCollisionState();
            BindLocalOwner();

            if (IsServer)  {
                FindFirstObjectByType<NetworkMatchState>()?.EvaluateReadyGate();
            }
        }

        public override void OnGainedOwnership() => BindLocalOwner();

        public override void OnLostOwnership()
        {
            ReleaseLocalOwner();
            ResetIntent();
            ResetFireStream();
        }

        protected override void OnOwnershipChanged(ulong previous, ulong current)
        {
            // Includes the server's remote-player copy, which never gains local ownership.
            ResetIntent();
            ResetFireStream();
        }

        public override void OnNetworkDespawn()  {
            ActiveTanks.Remove(this);

            if (_respawnCoroutine != null) {
                StopCoroutine(_respawnCoroutine);
                _respawnCoroutine = null;
            }

            
            // Projectiles are server-owned, so NGO owner-disconnect cleanup cannot do this for us.
            foreach (NetworkProjectile projectile in new List<NetworkProjectile>(_projectiles)) {
                if (projectile != null) {
                    projectile.DespawnFromServer();
                }
            }
            _projectiles.Clear();

            if (_weapon != null) {
                _weapon.enabled = false;
            }
            
            _turretYaw.OnValueChanged -= OnTurretYawChanged;
            _hasShield.OnValueChanged -= OnShieldChanged;
            _isDead.OnValueChanged -= OnDeadChanged;

            ReleaseLocalOwner();
            ResetIntent();
            ResetFireStream();
        }

        private void OnDisable()
        {
            ReleaseLocalOwner();
            _localIntent = default;
            _serverIntent.Reset();
            if (_weapon != null)
                _weapon.enabled = false;
            // Keep the sender sequence across component re-enables on the same spawned object.
            // Fire receiver ordering and cooldown also survive disable/re-enable.
        }

        private void OnEnable()
        {
            if (IsSpawned)
            {
                if (_weapon != null)
                    _weapon.enabled = IsServer && NetworkProjectile.IsValidPrefab(_weapon.ProjectilePrefab, NetworkManager);
                BindLocalOwner();
            }
        }
        
        public void ApplyDamage(int amount, GameObject source) {
            if (!IsSpawned || !IsServer || !isActiveAndEnabled || _isDead.Value || amount <= 0) {
                return;
            }

            NetworkTankController attacker = source != null ? source.GetComponentInParent<NetworkTankController>() : null;

            if (attacker == this) {
                return;
            }

            if (_hasShield.Value) {
                _hasShield.Value = false;
                Debug.Log($"[Server] Client {OwnerClientId}'s shield absorbed a shot.");
                return;
            }

            if (attacker != null && attacker.IsSpawned) {
                attacker._score.Value = (int)System.Math.Min(int.MaxValue, (long)attacker._score.Value + 1);
                
            }

            Debug.Log($"[Server] Client {OwnerClientId} eliminated by Client {(attacker != null ? attacker.OwnerClientId.ToString() : "unknown")}. Respawning in {respawnDelay}s.");
            HandleDeathOnServer();
        }

        internal bool TryGrantShield() {
            if (!IsSpawned || !IsServer || _isDead.Value || _hasShield.Value) {
                return false;
            }

            _hasShield.Value = true;
            return true;
        }

        private void HandleDeathOnServer() {
            _hasShield.Value = false;
            _serverIntent.Reset();
            _isDead.Value = true;

            if (_respawnCoroutine != null) {
                StopCoroutine(_respawnCoroutine);
            }
            
            _respawnCoroutine = StartCoroutine(RespawnRoutine());
        }

        private IEnumerator RespawnRoutine() {
            yield return new WaitForSeconds(respawnDelay);
            _respawnCoroutine = null;

            if (!IsSpawned || !IsServer)
                yield break;

            transform.SetPositionAndRotation(_spawnPosition, _spawnRotation);
            Physics.SyncTransforms();

            if (useTeleportOnRespawn && _networkTransform != null) {
                _networkTransform.Teleport(_spawnPosition, _spawnRotation, transform.localScale);
            }

            _hasShield.Value = false;
            _serverIntent.Reset();
            _isDead.Value = false;
        }

        public void SubmitLocalIntent(TankControlIntent intent)
        {
            if (CanReadLocalInput)
                _localIntent = intent.Sanitize();
        }

        public void SubmitLocalFire(Vector3 desiredAimWorldPoint) {
            if (CanReadLocalInput && _fireSequence < ulong.MaxValue && !_isDead.Value)
                RequestFireRpc(++_fireSequence, desiredAimWorldPoint);
        }

        [Rpc(SendTo.Server, Delivery = RpcDelivery.Reliable, InvokePermission = RpcInvokePermission.Owner)]
        private void RequestFireRpc(ulong requestSequence, Vector3 desiredAimWorldPoint,
            RpcParams rpcParams = default)
        {
            if (!IsSpawned || !IsServer || NetworkManager.ShutdownInProgress || _isDead.Value) {
                return;
            }

            ulong sender = rpcParams.Receive.SenderClientId;
            if (sender != OwnerClientId || !NetworkManager.ConnectedClients.TryGetValue(sender, out var client) ||
                client.PlayerObject != NetworkObject)
                return;

            if (!_serverFire.TryReceive(sender, OwnerClientId, requestSequence, desiredAimWorldPoint,
                _tank.TurretOrigin, out float shotYaw) || !isActiveAndEnabled ||
                _weapon == null || !_weapon.isActiveAndEnabled ||
                !NetworkProjectile.IsValidPrefab(_weapon.ProjectilePrefab, NetworkManager))
                return;

            // Execute immediately against current server state. Shot yaw never changes turretYaw or
            // TankSimulation.TurretYaw: continuous aim belongs exclusively to the movement stream.
            if (_weapon.TryFire(Time.timeAsDouble, shotYaw, out Projectile projectile) && projectile != null)
            {
                if (!projectile.GetComponent<NetworkProjectile>().SpawnOnServer(this))
                    Destroy(projectile.gameObject); // Failed before network spawn; never leave local gameplay.
            }
        }

        public void SubmitLocalReady(bool desiredReady)
        {
            if (CanReadLocalInput)
                RequestReadyRpc(desiredReady);
        }

        [Rpc(SendTo.Server, Delivery = RpcDelivery.Reliable, InvokePermission = RpcInvokePermission.Owner)]
        private void RequestReadyRpc(bool desiredReady, RpcParams rpcParams = default)
        {
            // validate sender == owner and PlayerObject == this NetworkObject
            if (!IsSpawned || !IsServer || NetworkManager.ShutdownInProgress)
                return;

            ulong sender = rpcParams.Receive.SenderClientId;
            // Check that the sender is the owner of this NetworkObject and that the sender's PlayerObject is this NetworkObject
            if (sender != OwnerClientId || !NetworkManager.ConnectedClients.TryGetValue(sender, out var client) ||
                client.PlayerObject != NetworkObject)
                return;

            NetworkMatchState match = FindFirstObjectByType<NetworkMatchState>();
            // Check that the match state exists, is spawned, is on the server, and can change ready state
            if (match == null || !match.IsSpawned || !match.IsServer || !match.CanChangeReady)
                return;

            // server writes ready.Value, then evaluates NetworkMatchState.
            _ready.Value = desiredReady;
            match.EvaluateReadyGate(); // Notify all clients of the new ready state and check if the match can start.
        }

        internal void RegisterProjectile(NetworkProjectile projectile) => _projectiles.Add(projectile);
        internal void UnregisterProjectile(NetworkProjectile projectile) => _projectiles.Remove(projectile);

        private void Update()
        {
            // runs for ALL replicated tanks on remote clients (both owned and opponent)
            if (smoothTurretYaw && IsSpawned && !IsServer && !_isDead.Value) {
                float t = 1f - Mathf.Exp(-turretSmoothSpeed * Time.deltaTime);
                _displayedTurretYaw = Mathf.LerpAngle(_displayedTurretYaw, _turretYaw.Value, t);
                _tank.ApplyReplicatedTurretYaw(_displayedTurretYaw);
            }

            if (!CanReadLocalInput || _isDead.Value || Time.unscaledTimeAsDouble < _nextSendTime) {
                return;
            }

            float rate = TankMath.IsFinite(inputSendRate) ? Mathf.Clamp(inputSendRate, 1f, 60f) : 20f;
            _nextSendTime = Time.unscaledTimeAsDouble + 1d / rate;
            // Host follows the same RPC/validation path as a remote owner. No catch-up bursts.
            SubmitIntentRpc(_localIntent.Throttle, _localIntent.Turn, _localIntent.AimWorldPoint,
                _localIntent.HasAimPoint, ++_sequence);
        }

        [Rpc(SendTo.Server, Delivery = RpcDelivery.Unreliable, InvokePermission = RpcInvokePermission.Owner)]
        private void SubmitIntentRpc(float throttle, float turn, Vector3 aimPoint, bool hasAimPoint, ulong inputSequence, RpcParams rpcParams = default) {
            if (!IsSpawned || !IsServer || !isActiveAndEnabled || _isDead.Value) {
                return;
            }

            _serverIntent.TryReceive(rpcParams.Receive.SenderClientId, OwnerClientId, inputSequence,
                new TankControlIntent(throttle, turn, aimPoint, hasAimPoint), Time.unscaledTimeAsDouble);
        }

        private void FixedUpdate() {
            if (!IsSpawned || !IsServer || _isDead.Value) {
                return;
            }

            float timeout = TankMath.IsFinite(inputTimeoutSeconds) ? Mathf.Max(0.1f, inputTimeoutSeconds) : 0.5f;
            _tank.Simulate(_serverIntent.Read(Time.unscaledTimeAsDouble, timeout), Time.fixedDeltaTime);
            
            
            float nextYaw = _tank.TurretYaw;
            if (turretYawDeadbandDegrees <= 0f || Mathf.Abs(Mathf.DeltaAngle(_turretYaw.Value, nextYaw)) >= turretYawDeadbandDegrees) {
                _turretYaw.Value = nextYaw;
            }
        }

        private void OnTurretYawChanged(float previous, float current) {
            if (!IsServer && !smoothTurretYaw) {
                _displayedTurretYaw = current;
                _tank.ApplyReplicatedTurretYaw(current);
            }
        }
        
        private void OnShieldChanged(bool previous, bool current) => ApplyVisualAndCollisionState();

        private void OnDeadChanged(bool previous, bool current) {
            if (!current) {
                _displayedTurretYaw = _turretYaw.Value;
                _tank.ApplyReplicatedTurretYaw(_displayedTurretYaw);
            }
            
            ApplyVisualAndCollisionState();
        }

        private void ApplyVisualAndCollisionState() {
            bool alive = !_isDead.Value;

            foreach (Renderer r in _tankRenderers) {
                if (r != null) {
                    r.enabled = alive;
                }
            }

            foreach (Collider c in _tankColliders) {
                if (c != null) {
                    c.enabled = alive;
                }
            }

            if (shieldVisual != null) {
                shieldVisual.SetActive(alive && _hasShield.Value);
            }
        }

        private void BindLocalOwner()
        {
            if (!CanReadLocalInput || _localSession != null)
                return;

            _localSession = FindFirstObjectByType<LocalNetworkSession>();
            if (_localSession == null)
                Debug.LogError("The local player needs a LocalNetworkSession in the gameplay scene.", this);
            else
                _localSession.BindLocalPlayer(this);
        }

        private void ReleaseLocalOwner()
        {
            if (_localSession != null)
                _localSession.ReleaseLocalPlayer(this);
            _localSession = null;
        }

        private void ResetIntent()
        {
            _localIntent = default;
            _serverIntent.Reset();
            _sequence = 0;
            _nextSendTime = 0d;
        }

        private void ResetFireStream()
        {
            _fireSequence = 0;
            _serverFire.Reset();
        }

    }
}
