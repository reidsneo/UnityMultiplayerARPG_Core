using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using Insthync.ManagedUpdating;
using LiteNetLib.Utils;
using LiteNetLibManager;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.AI;

namespace MultiplayerARPG
{
    [RequireComponent(typeof(NavMeshAgent))]
    public class NavMeshEntityMovement : BaseNetworkedGameEntityComponent<BaseGameEntity>, IEntityMovementComponent, IEntityMovementDataHandler, IManagedUpdate
    {
        protected const float MIN_MAGNITUDE_TO_DETERMINE_MOVING = 0.01f;
        protected const float MIN_DISTANCE_TO_SIMULATE_MOVEMENT = 0.01f;
        protected const float TIMESTAMP_TO_UNITY_TIME_MULTIPLIER = 0.001f;
        protected const float MIN_REMOTE_SIMULATION_DELTA_TIME = 0.05f;
        protected static readonly ProfilerMarker s_UpdateProfilerMarker = new ProfilerMarker("NavMeshEntityMovement - Update");

        [Header("Movement Settings")]
        public ObstacleAvoidanceType obstacleAvoidanceWhileMoving = ObstacleAvoidanceType.MedQualityObstacleAvoidance;
        public ObstacleAvoidanceType obstacleAvoidanceWhileStationary = ObstacleAvoidanceType.NoObstacleAvoidance;
        public MovementSecure movementSecure = MovementSecure.NotSecure;

        [Header("Dashing")]
        public EntityMovementForceApplierData dashingForceApplier = EntityMovementForceApplierData.CreateDefault();

        [Header("Networking Settings")]
        public float snapThreshold = 5.0f;

        public NavMeshAgent CacheNavMeshAgent { get; private set; }
        public IEntityTeleportPreparer TeleportPreparer { get; protected set; }
        public bool IsPreparingToTeleport { get { return TeleportPreparer != null && TeleportPreparer.IsPreparingToTeleport; } }
        public float StoppingDistance
        {
            get { return CacheNavMeshAgent.stoppingDistance; }
        }
        public MovementState MovementState { get; protected set; }
        public ExtraMovementState ExtraMovementState { get; protected set; }
        public DirectionVector2 Direction2D { get { return Vector2.down; } set { } }
        public float CurrentMoveSpeed { get { return CacheNavMeshAgent.isStopped ? 0f : CacheNavMeshAgent.speed; } }

        private LogicUpdater _logicUpdater;

        // Input codes
        protected bool _isDashing;
        protected Vector3 _inputDirection;
        protected ExtraMovementState _tempExtraMovementState;
        protected bool _moveByDestination;

        // Move simulate codes
        protected readonly List<EntityMovementForceApplier> _movementForceAppliers = new List<EntityMovementForceApplier>();
        protected IEntityMovementForceUpdateListener[] _forceUpdateListeners;

        // Client state codes
        protected EntityMovementInput _oldInput;
        protected EntityMovementInput _currentInput;
        protected bool _sendingDash;

        // State simulate codes
        protected float? _lagMoveSpeedRate;

        // Turn simulate codes
        protected bool _lookRotationApplied;
        protected float _yAngle;
        protected float _targetYAngle;
        protected float _yTurnSpeed;
        private float? _remoteTargetYAngle;

        // Teleport codes
        protected bool _isTeleporting;
        protected bool _stillMoveAfterTeleport;

        // Peers accept codes
        protected bool _acceptedDash;
        protected long _acceptedPositionTimestamp;
        protected MovementState _acceptedMovementStateBeforeStopped;
        protected ExtraMovementState _acceptedExtraMovementStateBeforeStopped;
        private float _largeCorrectionStartedAt = -1f;

        // Server validate codes
        private Vector3? _acceptedPosition = null;
        private float _accumulateDeltaTime = 0f;
        private float _accumulateDiffMoveDist = 0f;
        protected bool _isServerWaitingTeleportConfirm;

        // Client confirm codes
        protected bool _isClientConfirmingTeleport;
        protected bool _isStarted;

        protected virtual void Awake()
        {
            // Prepare nav mesh agent component
            CacheNavMeshAgent = gameObject.GetOrAddComponent<NavMeshAgent>();
            TeleportPreparer = gameObject.GetComponent<IEntityTeleportPreparer>();
            _forceUpdateListeners = gameObject.GetComponents<IEntityMovementForceUpdateListener>();

            // Disable unused component
            LiteNetLibTransform disablingComp = gameObject.GetComponent<LiteNetLibTransform>();
            if (disablingComp != null)
            {
                Logging.LogWarning(nameof(NavMeshEntityMovement), "You can remove `LiteNetLibTransform` component from game entity, it's not being used anymore [" + name + "]");
                disablingComp.enabled = false;
            }
            Rigidbody rigidBody = gameObject.GetComponent<Rigidbody>();
            if (rigidBody != null)
            {
                rigidBody.useGravity = false;
                rigidBody.isKinematic = true;
            }
            // Setup
            _yAngle = _targetYAngle = EntityTransform.eulerAngles.y;
            _lookRotationApplied = true;
            _isClientConfirmingTeleport = true;
            _isStarted = true;
        }

        private void OnEnable()
        {
            // MMO: enabling a NavMeshAgent whose transform is far from the
            // baked mesh makes Unity log "Failed to create agent..." and leave
            // the component disabled — previously this also aborted the update
            // registration. Register first; enable the agent only when a
            // NavMesh is actually nearby. Off-mesh spawns are recovered by
            // ReadServerStateAtClient instead (it samples + warps from the
            // server's ground-snapped movement states).
            UpdateManager.Register(this);
            if (CacheNavMeshAgent.enabled)
                return;
            UnityEngine.AI.NavMeshHit mmoNavHit;
            if (UnityEngine.AI.NavMesh.SamplePosition(
                    EntityTransform.position, out mmoNavHit, 10f, CacheNavMeshAgent.areaMask))
            {
                CacheNavMeshAgent.enabled = true;
            }
        }

        private void OnDisable()
        {
            CacheNavMeshAgent.enabled = false;
            UpdateManager.Unregister(this);
        }

        public override void OnIdentityInitialize()
        {
            Entity.CurrentGameManager.EntityMovementDataHandlers.TryRemove(ObjectId, out _);
            Entity.CurrentGameManager.EntityMovementDataHandlers.TryAdd(ObjectId, this);
        }

        public override void OnNetworkDestroy(byte reasons)
        {
            Entity.CurrentGameManager.EntityMovementDataHandlers.TryRemove(ObjectId, out _);
        }

        public void KeyMovement(Vector3 moveDirection, MovementState movementState)
        {
            if (!Entity.CanMove())
                return;
            if (CanPredictMovement())
            {
                // Always apply movement to owner client (it's client prediction for server auth movement)
                _inputDirection = moveDirection;
                if (_inputDirection.sqrMagnitude > 0)
                {
                    _moveByDestination = false;
                    CacheNavMeshAgent.updatePosition = true;
                    CacheNavMeshAgent.updateRotation = false;
                    if (CacheNavMeshAgent.isOnNavMesh)
                        CacheNavMeshAgent.isStopped = true;
                }
                if (!_isDashing)
                    _isDashing = movementState.Has(MovementState.IsDash);
            }
        }

        public void PointClickMovement(Vector3 position)
        {
            if (!Entity.CanMove())
                return;
            if (CanPredictMovement())
            {
                // Always apply movement to owner client (it's client prediction for server auth movement)
                SetMovePaths(position);
            }
        }

        public void SetExtraMovementState(ExtraMovementState extraMovementState)
        {
            if (!Entity.CanMove())
                return;
            if (CanPredictMovement())
            {
                // Always apply movement to owner client (it's client prediction for server auth movement)
                _tempExtraMovementState = extraMovementState;
            }
        }

        public void StopMove()
        {
            if (movementSecure == MovementSecure.ServerAuthoritative)
            {
                // Send movement input to server, then server will apply movement and sync transform to clients
                _currentInput = Entity.SetInputStop(_currentInput);
            }
            StopMoveFunction();
        }

        private void StopMoveFunction()
        {
            _inputDirection = Vector3.zero;
            _moveByDestination = false;
            CacheNavMeshAgent.updatePosition = false;
            CacheNavMeshAgent.updateRotation = false;
            if (CacheNavMeshAgent.isOnNavMesh)
                CacheNavMeshAgent.isStopped = true;
        }

        public void SetLookRotation(Quaternion rotation, bool immediately)
        {
            if (!Entity.CanMove() || !Entity.CanTurn())
                return;
            if (CanPredictMovement())
            {
                // Always apply movement to owner client (it's client prediction for server auth movement)
                _targetYAngle = rotation.eulerAngles.y;
                _lookRotationApplied = false;
                if (immediately)
                    TurnImmediately(_targetYAngle);
            }
        }

        public Quaternion GetLookRotation()
        {
            return Quaternion.Euler(0f, EntityTransform.eulerAngles.y, 0f);
        }

        public void SetSmoothTurnSpeed(float turnDuration)
        {
            _yTurnSpeed = turnDuration;
        }

        public float GetSmoothTurnSpeed()
        {
            return _yTurnSpeed;
        }

        public async void Teleport(Vector3 position, Quaternion rotation, bool stillMoveAfterTeleport)
        {
            if (!IsServer)
            {
                Logging.LogWarning(nameof(NavMeshEntityMovement), "Teleport function shouldn't be called at client [" + name + "]");
                return;
            }
            if (IsPreparingToTeleport)
                return;
            if (IsServer && !IsOwnerClientOrOwnedByServer)
                _isServerWaitingTeleportConfirm = true;
            _acceptedPosition = position;
            _isTeleporting = true;
            _stillMoveAfterTeleport = stillMoveAfterTeleport;
            if (TeleportPreparer != null)
                await TeleportPreparer.PrepareToTeleport(position, rotation);
            OnTeleport(position, rotation.eulerAngles.y, stillMoveAfterTeleport);
        }

        public bool FindGroundedPosition(Vector3 fromPosition, float findDistance, out Vector3 result)
        {
            result = fromPosition;
            float findDist = 1f;
            NavMeshHit navHit;
            while (!NavMesh.SamplePosition(fromPosition, out navHit, findDist, NavMesh.AllAreas))
            {
                findDist += 1f;
                if (findDist > findDistance)
                    return false;
            }
            result = navHit.position;
            return true;
        }

        public void ApplyForce(ApplyMovementForceMode mode, Vector3 direction, ApplyMovementForceSourceType sourceType, int sourceDataId, int sourceLevel, float force, float deceleration, float duration)
        {
            if (!IsServer)
                return;
            if (mode.IsReplaceMovement())
            {
                // Can have only one replace movement force applier, so remove stored ones
                _movementForceAppliers.RemoveReplaceMovementForces();
            }
            _movementForceAppliers.Add(new EntityMovementForceApplier()
                .Apply(mode, direction, sourceType, sourceDataId, sourceLevel, force, deceleration, duration));
        }

        public EntityMovementForceApplier FindForceByActionKey(ApplyMovementForceSourceType sourceType, int sourceDataId)
        {
            return _movementForceAppliers.FindBySource(sourceType, sourceDataId);
        }

        public void ClearAllForces()
        {
            if (!IsServer)
                return;
            _movementForceAppliers.Clear();
        }

        protected float GetPathRemainingDistance()
        {
            if (CacheNavMeshAgent.pathPending ||
                CacheNavMeshAgent.pathStatus == NavMeshPathStatus.PathInvalid)
                return -1f;

            return CacheNavMeshAgent.remainingDistance;
        }

        protected float GetPathRemainingDistanceByCorners()
        {
            if (CacheNavMeshAgent.pathPending ||
                CacheNavMeshAgent.pathStatus == NavMeshPathStatus.PathInvalid)
                return -1f;

            Vector3[] corners = CacheNavMeshAgent.path.corners;
            float distance = 0.0f;
            for (int i = 0; i < corners.Length - 1; ++i)
            {
                distance += Vector3.Distance(corners[i], corners[i + 1]);
            }
            return distance;
        }

        public virtual void ManagedUpdate()
        {
            using (s_UpdateProfilerMarker.Auto())
            {
                float deltaTime = Time.deltaTime;
                UpdateMovement(deltaTime);
                UpdateRotation(deltaTime);
                _isDashing = false;
                _acceptedDash = false;
            }
        }

        public void UpdateMovement(float deltaTime)
        {
            if (IsPreparingToTeleport)
                return;

            // Prepare speed
            float prepareMoveSpeed = Entity.GetMoveSpeed();
            // MMO/Rust-server: remote NavMesh followers chase the LIVE server
            // position at the entity's own move speed. Equal speeds never
            // close a deficit opened by path-reset acceleration loss or
            // delivery hiccups, so a wandering actor can trail seconds of
            // travel behind while walking "correctly". Ramp a bounded
            // catch-up multiplier from the trailing distance (the stock kit
            // leaves remote-entity speed adjustment as a TODO; the Simples
            // family only handles the owner's RTT ramp).
            if (!IsServer && !IsOwnerClient && CacheNavMeshAgent.hasPath)
            {
                float trailingDistance = Vector3.Distance(
                    CacheNavMeshAgent.destination, EntityTransform.position);
                if (trailingDistance > 0.25f)
                    prepareMoveSpeed *= Mathf.Min(1f + trailingDistance * 0.5f, 2f);
            }
            CacheNavMeshAgent.speed = prepareMoveSpeed;

            ApplyMovementForceMode replaceMovementForceApplierMode = ApplyMovementForceMode.Default;
            // Update force applying
            // Dashing
            if (_acceptedDash || _isDashing)
            {
                _sendingDash = true;
                // Can have only one replace movement force applier, so remove stored ones
                _movementForceAppliers.RemoveReplaceMovementForces();
                _movementForceAppliers.Add(new EntityMovementForceApplier().Apply(
                    ApplyMovementForceMode.Dash, EntityTransform.forward, ApplyMovementForceSourceType.None, 0, 0, dashingForceApplier));
            }

            // Apply Forces
            _forceUpdateListeners.OnPreUpdateForces(_movementForceAppliers);
            _movementForceAppliers.UpdateForces(deltaTime,
                Entity.GetMoveSpeed(MovementState.Forward, ExtraMovementState.None),
                out Vector3 forceMotion, out EntityMovementForceApplier replaceMovementForceApplier);
            _forceUpdateListeners.OnPostUpdateForces(_movementForceAppliers);

            // Replace player's movement by this
            if (replaceMovementForceApplier != null)
            {
                // Still dashing to add dash to movement state
                replaceMovementForceApplierMode = replaceMovementForceApplier.Mode;
                // Force turn to dashed direction
                _targetYAngle = Quaternion.LookRotation(replaceMovementForceApplier.Direction).eulerAngles.y;
                // Change move speed to dash force
                if (CacheNavMeshAgent.hasPath)
                {
                    CacheNavMeshAgent.isStopped = true;
                }
                if (CacheNavMeshAgent.isOnNavMesh)
                {
                    CacheNavMeshAgent.Move(replaceMovementForceApplier.CurrentSpeed * replaceMovementForceApplier.Direction * deltaTime);
                }
            }

            if (forceMotion.magnitude > 0 && CacheNavMeshAgent.isOnNavMesh)
            {
                CacheNavMeshAgent.Move(forceMotion * deltaTime);
            }

            bool isStationary = !CacheNavMeshAgent.isOnNavMesh || CacheNavMeshAgent.isStopped || GetPathRemainingDistance() <= CacheNavMeshAgent.stoppingDistance;
            if (CanPredictMovement())
            {
                CacheNavMeshAgent.obstacleAvoidanceType = isStationary ? obstacleAvoidanceWhileStationary : obstacleAvoidanceWhileMoving;
                MovementState = MovementState.IsGrounded;
                if (!replaceMovementForceApplierMode.IsReplaceMovement())
                {
                    if (_inputDirection.sqrMagnitude > 0f)
                    {
                        // Moving by WASD keys
                        CacheNavMeshAgent.Move(_inputDirection * CacheNavMeshAgent.speed * deltaTime);
                        MovementState |= MovementState.Forward;
                        // Turn character to destination
                        if (_lookRotationApplied && Entity.CanTurn())
                            _targetYAngle = Quaternion.LookRotation(_inputDirection).eulerAngles.y;
                    }
                    else
                    {
                        // Moving by clicked position
                        MovementState |= CacheNavMeshAgent.velocity.magnitude > MIN_MAGNITUDE_TO_DETERMINE_MOVING ? MovementState.Forward : MovementState.None;
                        // Turn character to destination
                        if (_lookRotationApplied && Entity.CanTurn() && CacheNavMeshAgent.velocity.magnitude > MIN_MAGNITUDE_TO_DETERMINE_MOVING)
                            _targetYAngle = Quaternion.LookRotation(CacheNavMeshAgent.velocity.normalized).eulerAngles.y;
                    }
                }
                // Update extra movement state
                ExtraMovementState = this.ValidateExtraMovementState(MovementState, _tempExtraMovementState);
                // Set current input
                _currentInput = Entity.SetInputMovementState(_currentInput, MovementState);
                _currentInput = Entity.SetInputExtraMovementState(_currentInput, ExtraMovementState);
                if (_inputDirection.sqrMagnitude > 0f)
                {
                    _currentInput = Entity.SetInputIsKeyMovement(_currentInput, true);
                    _currentInput = Entity.SetInputPosition(_currentInput, EntityTransform.position);
                }
                else if (_moveByDestination)
                {
                    _currentInput = Entity.SetInputIsKeyMovement(_currentInput, false);
                    _currentInput = Entity.SetInputPosition(_currentInput, CacheNavMeshAgent.destination);
                }
            }
            else if (IsClient)
            {
                // Have to check `IsClient` because only clients will simulate movement by `SetMovePath` function
                // Disable obstacle avoidance because it won't predict movement, it is just moving to destination without obstacle avoidance
                CacheNavMeshAgent.obstacleAvoidanceType = ObstacleAvoidanceType.NoObstacleAvoidance;
                if (CacheNavMeshAgent.velocity.magnitude > MIN_MAGNITUDE_TO_DETERMINE_MOVING)
                {
                    MovementState = _acceptedMovementStateBeforeStopped;
                }
                else
                {
                    MovementState = MovementState.IsGrounded;
                }
                // Always use server's ExtraMovementState for remote clients to preserve crawl/etc. state
                ExtraMovementState = _acceptedExtraMovementStateBeforeStopped;
            }

            if (replaceMovementForceApplierMode == ApplyMovementForceMode.Dash)
                MovementState |= MovementState.IsDash;

            _currentInput = Entity.SetInputYAngle(_currentInput, EntityTransform.eulerAngles.y);
        }

        public void UpdateRotation(float deltaTime)
        {
            if (_yTurnSpeed <= 0f)
                _yAngle = _targetYAngle;
            else if (Mathf.Abs(_yAngle - _targetYAngle) > 1f)
                _yAngle = Mathf.LerpAngle(_yAngle, _targetYAngle, _yTurnSpeed * deltaTime);
            _lookRotationApplied = true;
            RotateY();
        }

        public Bounds GetMovementBounds()
        {
            Vector3 agentPosition = transform.position;
            Vector3 lossyScale = transform.lossyScale;

            // Calculate the scaled extents using lossy scale
            float scaledRadius = CacheNavMeshAgent.radius * Mathf.Max(lossyScale.x, lossyScale.z);
            float scaledHeight = CacheNavMeshAgent.height * lossyScale.y;
            float baseOffset = CacheNavMeshAgent.baseOffset * lossyScale.y;

            // Adjust the center to include the baseOffset and scale
            Vector3 center = new Vector3(agentPosition.x, agentPosition.y + baseOffset + (scaledHeight * 0.5f), agentPosition.z);
            Vector3 size = new Vector3(scaledRadius * 2, scaledHeight, scaledRadius * 2);
            return new Bounds(center, size);
        }

        private void RotateY()
        {
            EntityTransform.eulerAngles = new Vector3(0f, _yAngle, 0f);
        }

        private void SetMovePaths(Vector3 position)
        {
            if (!Entity.CanMove())
                return;
            _inputDirection = Vector3.zero;
            _moveByDestination = true;
            CacheNavMeshAgent.updatePosition = true;
            CacheNavMeshAgent.updateRotation = false;
            if (CacheNavMeshAgent.isOnNavMesh)
            {
                CacheNavMeshAgent.isStopped = false;

                NavMeshPath path = new NavMeshPath();
                NavMesh.CalculatePath(transform.position, position, CacheNavMeshAgent.areaMask, path);
                CacheNavMeshAgent.SetPath(path);
            }
        }

        public bool WriteClientState(long writeTimestamp, NetDataWriter writer, out bool shouldSendReliably)
        {
            shouldSendReliably = false;
            if (!_isStarted)
                return false;
            if (movementSecure == MovementSecure.NotSecure && IsOwnerClient && !IsServer)
            {
                // Sync transform from owner client to server (except it's both owner client and server)
                if (_sendingDash)
                {
                    shouldSendReliably = true;
                    MovementState |= MovementState.IsDash;
                }
                else
                {
                    MovementState &= ~MovementState.IsDash;
                }
                if (_isClientConfirmingTeleport)
                {
                    shouldSendReliably = true;
                    MovementState |= MovementState.IsTeleport;
                }
                this.ClientWriteSyncTransform3D(writer);
                _sendingDash = false;
                _isClientConfirmingTeleport = false;
                return true;
            }
            if (movementSecure == MovementSecure.ServerAuthoritative && IsOwnerClient && !IsServer)
            {
                _currentInput = Entity.SetInputExtraMovementState(_currentInput, _tempExtraMovementState);
                if (_sendingDash)
                {
                    shouldSendReliably = true;
                    _currentInput = Entity.SetInputDash(_currentInput);
                }
                else
                {
                    _currentInput = Entity.ClearInputDash(_currentInput);
                }
                if (_isClientConfirmingTeleport)
                {
                    shouldSendReliably = true;
                    _currentInput.MovementState |= MovementState.IsTeleport;
                }
                if (Entity.DifferInputEnoughToSend(_oldInput, _currentInput, out EntityMovementInputState inputState))
                {
                    if (!_currentInput.IsKeyMovement)
                    {
                        // Point click should be reliably
                        shouldSendReliably = true;
                    }
                    this.ClientWriteMovementInput3D(writer, inputState, _currentInput);
                    _sendingDash = false;
                    _isClientConfirmingTeleport = false;
                    _oldInput = _currentInput;
                    _currentInput = null;
                    return true;
                }
            }
            return false;
        }

        public bool WriteServerState(long writeTimestamp, NetDataWriter writer, out bool shouldSendReliably)
        {
            shouldSendReliably = false;
            if (!_isStarted)
                return false;
            if (_sendingDash)
            {
                shouldSendReliably = true;
                MovementState |= MovementState.IsDash;
            }
            else
            {
                MovementState &= ~MovementState.IsDash;
            }
            if (_isTeleporting)
            {
                shouldSendReliably = true;
                if (_stillMoveAfterTeleport)
                    MovementState |= MovementState.IsTeleport;
                else
                    MovementState = MovementState.IsTeleport;
            }
            else
            {
                MovementState &= ~MovementState.IsTeleport;
            }
            // Sync transform from server to all clients (include owner client)
            this.ServerWriteSyncTransform3D(_movementForceAppliers, writer);
            _isTeleporting = false;
            _stillMoveAfterTeleport = false;
            return true;
        }

        public void ReadClientStateAtServer(long peerTimestamp, NetDataReader reader)
        {
            switch (movementSecure)
            {
                case MovementSecure.NotSecure:
                    ReadSyncTransformAtServer(peerTimestamp, reader);
                    break;
                case MovementSecure.ServerAuthoritative:
                    ReadMovementInputAtServer(peerTimestamp, reader);
                    break;
            }
        }

        public async void ReadServerStateAtClient(long peerTimestamp, NetDataReader reader)
        {
            reader.ClientReadSyncTransformMessage3D(out MovementState movementState, out ExtraMovementState extraMovementState, out Vector3 position, out float yAngle, out List<EntityMovementForceApplier> movementForceAppliers);
            if (IsServer)
            {
                // Don't read and apply transform, because it was done at server
                return;
            }
            if (IsPreparingToTeleport)
            {
                // Not ready to apply transform
                return;
            }
            _movementForceAppliers.Clear();
            _movementForceAppliers.AddRange(movementForceAppliers);
            // The Rust simulation currently follows the exported collision
            // surface while this component follows Unity's baked NavMesh.
            // Those surfaces can differ by a small amount. Project ordinary
            // remote movement onto the client NavMesh once per received state
            // so a valid server walk never becomes a partial/invalid client
            // path followed by a corrective warp.
            Vector3 remoteNavPosition = position;
            UnityEngine.AI.NavMeshHit remoteNavHit = default;
            bool hasRemoteNavPosition = false;
            if (!IsOwnerClient)
            {
                hasRemoteNavPosition = UnityEngine.AI.NavMesh.SamplePosition(
                    position, out remoteNavHit, 10f, CacheNavMeshAgent.areaMask);
            }
            if (hasRemoteNavPosition)
                remoteNavPosition = remoteNavHit.position;
            // MMO: a server-owned remote agent can instantiate off the NavMesh
            // (server ground sampling differs slightly from the baked mesh).
            // Unity disables the NavMeshAgent in that case ("Failed to create
            // agent..."), which makes every later SetMovePaths no-op and the
            // character only snap-moves every `snapThreshold` meters. Re-enable
            // and sample the nearest NavMesh point (the server Y can be off
            // the baked mesh when map geometry export is approximate), then
            // Warp there so agent pathing activates.
            if (hasRemoteNavPosition && !CacheNavMeshAgent.isOnNavMesh)
            {
                // Move the transform onto the NavMesh BEFORE enabling the
                // agent: enabling an off-mesh agent fails and leaves the
                // component in an enabled-but-invalid native state. Recreate
                // it even when `enabled` is already true; otherwise Warp()
                // remains a no-op and the remote actor only appears to move
                // when a later correction snaps its Transform.
                if (CacheNavMeshAgent.enabled)
                    CacheNavMeshAgent.enabled = false;
                EntityTransform.position = remoteNavPosition;
                CacheNavMeshAgent.enabled = true;
                if (CacheNavMeshAgent.isOnNavMesh)
                    CacheNavMeshAgent.Warp(remoteNavPosition);
            }
            // No NavMesh within 10m: keep the transform where it is rather
            // than tracking a possibly-under-terrain server Y (invisible
            // entity). The server position will recover on later states.
            if (movementState.Has(MovementState.IsTeleport))
            {
                _largeCorrectionStartedAt = -1f;
                // Server requested to teleport
                if (TeleportPreparer != null)
                    await TeleportPreparer.PrepareToTeleport(position, Quaternion.Euler(0f, yAngle, 0f));
                OnTeleport(position, yAngle, movementState != MovementState.IsTeleport);
            }
            else if (_acceptedPositionTimestamp <= peerTimestamp)
            {
                // Prepare time
                long deltaTime = _acceptedPositionTimestamp > 0 ? (peerTimestamp - _acceptedPositionTimestamp) : 0;
                float unityDeltaTime = (float)(deltaTime * TIMESTAMP_TO_UNITY_TIME_MULTIPLIER);
                float correctionDistance = Vector3.Distance(
                    hasRemoteNavPosition ? remoteNavPosition : position,
                    EntityTransform.position);
                if (correctionDistance >= snapThreshold)
                {
                    // A delayed or coalesced WebSocket state can be more than
                    // snapThreshold away even though this is ordinary walking.
                    // Follow the authoritative destination first and only warp
                    // when the error remains large for a sustained interval.
                    if (movementSecure == MovementSecure.ServerAuthoritative || !IsOwnerClient)
                    {
                        if (_largeCorrectionStartedAt < 0f)
                            _largeCorrectionStartedAt = Time.unscaledTime;

                        if (!IsOwnerClient && hasRemoteNavPosition)
                        {
                            RemoteTurnSimulation(yAngle, unityDeltaTime);
                            SetMovePaths(remoteNavPosition);
                        }

                        if (hasRemoteNavPosition &&
                            Time.unscaledTime - _largeCorrectionStartedAt >= 0.5f)
                        {
                            EntityTransform.eulerAngles = new Vector3(0, yAngle, 0);
                            if (CacheNavMeshAgent.isOnNavMesh)
                                CacheNavMeshAgent.Warp(remoteNavPosition);
                            _largeCorrectionStartedAt = -1f;
                        }
                    }
                }
                else if (!IsOwnerClient && hasRemoteNavPosition)
                {
                    _largeCorrectionStartedAt = -1f;
                    RemoteTurnSimulation(yAngle, unityDeltaTime);
                    // MMO/Rust-server: the 20 Hz movement stream re-paths on
                    // every state; path recompute churn plus auto-braking
                    // near the tiny remaining distance cuts the agent's
                    // effective speed below the server's and opens a
                    // trailing deficit that equal speeds never close. Only
                    // re-path when the fresh target meaningfully moved, and
                    // never auto-brake or stop-short of a remote target: the
                    // stopping-distance slack belongs to the SERVER's combat
                    // positioning and is already baked into the positions it
                    // streams — a remote mirror must walk to them exactly.
                    CacheNavMeshAgent.autoBraking = false;
                    CacheNavMeshAgent.stoppingDistance = 0f;
                    if (!CacheNavMeshAgent.hasPath
                        || Vector3.Distance(CacheNavMeshAgent.destination, remoteNavPosition) > 0.25f)
                        SetMovePaths(remoteNavPosition);
                }
                else
                {
                    _largeCorrectionStartedAt = -1f;
                }
                if (movementState.HasDirectionMovement())
                {
                    _acceptedMovementStateBeforeStopped = movementState;
                    _acceptedExtraMovementStateBeforeStopped = extraMovementState;
                }
                _acceptedPositionTimestamp = peerTimestamp;
            }
            if (!IsOwnerClient && movementState.Has(MovementState.IsDash))
            {
                _acceptedDash = true;
                TurnImmediately(yAngle);
            }
        }

        public void ReadMovementInputAtServer(long peerTimestamp, NetDataReader reader)
        {
            if (IsOwnerClient)
            {
                // Don't read and apply inputs, because it was done (this is both owner client and server)
                return;
            }
            if (movementSecure == MovementSecure.NotSecure)
            {
                // Movement handling at client, so don't read movement inputs from client (but have to read transform)
                return;
            }
            reader.ReadMovementInputMessage3D(out EntityMovementInputState inputState, out EntityMovementInput entityMovementInput);
            if (entityMovementInput.MovementState.Has(MovementState.IsTeleport))
            {
                // Teleport confirming from client
                _isServerWaitingTeleportConfirm = false;
            }
            if (_isServerWaitingTeleportConfirm)
            {
                // Waiting for teleport confirming
                return;
            }
            if (!Entity.CanMove())
            {
                // It can't move, so don't move
                return;
            }
            if (_acceptedPositionTimestamp > peerTimestamp)
            {
                // Invalid timestamp
                return;
            }
            // Prepare time
            long deltaTime = _acceptedPositionTimestamp > 0 ? (peerTimestamp - _acceptedPositionTimestamp) : 0;
            float unityDeltaTime = (float)(deltaTime * TIMESTAMP_TO_UNITY_TIME_MULTIPLIER);
            _tempExtraMovementState = entityMovementInput.ExtraMovementState;
            if (inputState.Has(EntityMovementInputState.PositionChanged))
            {
                SetMovePaths(entityMovementInput.Position);
            }
            if (inputState.Has(EntityMovementInputState.RotationChanged))
            {
                RemoteTurnSimulation(entityMovementInput.YAngle, unityDeltaTime);
            }
            if (entityMovementInput.MovementState.Has(MovementState.IsDash))
            {
                _acceptedDash = true;
                if (_remoteTargetYAngle.HasValue)
                    TurnImmediately(_remoteTargetYAngle.Value);
                else
                    TurnImmediately(_targetYAngle);
            }
            if (inputState.Has(EntityMovementInputState.IsStopped))
            {
                StopMoveFunction();
            }
            _acceptedPositionTimestamp = peerTimestamp;
        }

        public void ReadSyncTransformAtServer(long peerTimestamp, NetDataReader reader)
        {
            if (IsOwnerClient)
            {
                // Don't read and apply transform, because it was done (this is both owner client and server)
                return;
            }
            if (movementSecure == MovementSecure.ServerAuthoritative)
            {
                // Movement handling at server, so don't read sync transform from client
                return;
            }
            reader.ServerReadSyncTransformMessage3D(out MovementState movementState, out ExtraMovementState extraMovementState, out Vector3 position, out float yAngle);
            if (movementState.Has(MovementState.IsTeleport))
            {
                // Teleport confirming from client
                _isServerWaitingTeleportConfirm = false;
            }
            if (_isServerWaitingTeleportConfirm)
            {
                // Waiting for teleport confirming
                return;
            }
            if (_acceptedPositionTimestamp > peerTimestamp)
            {
                // Invalid timestamp
                return;
            }
            // Prepare time
            long deltaTime = _acceptedPositionTimestamp > 0 ? (peerTimestamp - _acceptedPositionTimestamp) : 0;
            float unityDeltaTime = (float)(deltaTime * TIMESTAMP_TO_UNITY_TIME_MULTIPLIER);
            // Prepare movement state
            MovementState = movementState;
            ExtraMovementState = extraMovementState;
            // Prepare data for validation
            Vector3 oldPos = _acceptedPosition.HasValue ? _acceptedPosition.Value : EntityTransform.position;
            Vector3 newPos = position;
            // Calculate moveable distance
            float moveSpd = Entity.GetMoveSpeed(movementState, extraMovementState);
            float moveableDist = moveSpd * unityDeltaTime;
            if (moveableDist < 0.001f)
                moveableDist = 0.001f;
            // Movement validating, if it is valid, set the position follow the client, if not set position to proper one and tell client to teleport
            float clientMoveDist = Vector3.Distance(oldPos, newPos);
            // Increase accumulate data to detect hacking
            float moveDistDiff = clientMoveDist > moveableDist ? (clientMoveDist - moveableDist) : 0f;
            _accumulateDeltaTime += unityDeltaTime;
            _accumulateDiffMoveDist += moveDistDiff;
            if (!IsClient)
            {
                // If it is not a client, don't have to simulate movement, just set the position (but still simulate gravity)
                _acceptedPosition = newPos;
                EntityTransform.position = newPos;
                // Update character rotation
                RemoteTurnSimulation(yAngle, unityDeltaTime);
            }
            else
            {
                // It's both server and client, simulate movement
                if (Vector3.Distance(position, EntityTransform.position) > MIN_DISTANCE_TO_SIMULATE_MOVEMENT)
                {
                    _acceptedPosition = newPos;
                    SetMovePaths(position);
                }
                RemoteTurnSimulation(yAngle, unityDeltaTime);
            }
            if (movementState.Has(MovementState.IsDash))
            {
                _acceptedDash = true;
                TurnImmediately(yAngle);
            }
            _acceptedPositionTimestamp = peerTimestamp;
        }

        protected virtual Vector3 GetMoveablePosition(Vector3 oldPos, Vector3 newPos, float clientMoveDist, float moveableDist)
        {
            Vector3 dir = (newPos.GetXZ() - oldPos.GetXZ()).normalized;
            Vector3 deltaMove = dir * Mathf.Min(clientMoveDist, moveableDist);
            return oldPos + deltaMove;
        }

        protected virtual void OnTeleport(Vector3 position, float yAngle, bool stillMoveAfterTeleport)
        {
            _inputDirection = Vector3.zero;
            _moveByDestination = false;
            Vector3 beforeWarpDest = CacheNavMeshAgent.destination;
            CacheNavMeshAgent.Warp(position);
            if (!stillMoveAfterTeleport && CacheNavMeshAgent.isOnNavMesh)
                CacheNavMeshAgent.isStopped = true;
            if (stillMoveAfterTeleport && CacheNavMeshAgent.isOnNavMesh)
                CacheNavMeshAgent.SetDestination(beforeWarpDest);
            TurnImmediately(yAngle);
            if (!IsServer && IsOwnerClient)
                _isClientConfirmingTeleport = true;
        }

        public bool CanPredictMovement()
        {
            return Entity.IsOwnerClient || (Entity.IsOwnerClientOrOwnedByServer && movementSecure == MovementSecure.NotSecure) || (Entity.IsServer && movementSecure == MovementSecure.ServerAuthoritative);
        }

        public void RemoteTurnSimulation(float yAngle, float deltaTime)
        {
            if (!IsClient)
            {
                // Turn to target immediately
                TurnImmediately(yAngle);
                return;
            }
            // Will turn smoothly later
            _targetYAngle = yAngle;
            if (deltaTime < MIN_REMOTE_SIMULATION_DELTA_TIME)
                deltaTime = MIN_REMOTE_SIMULATION_DELTA_TIME;
            _yTurnSpeed = 1f / deltaTime;
        }

        public void TurnImmediately(float yAngle)
        {
            _yAngle = _targetYAngle = yAngle;
            RotateY();
        }

        public void ApplyRemoteTurnAngle()
        {
            if (_remoteTargetYAngle.HasValue)
            {
                _targetYAngle = _remoteTargetYAngle.Value;
                _remoteTargetYAngle = null;
            }
        }

        public bool AllowToJump()
        {
            return false;
        }

        public bool AllowToDash()
        {
            return true;
        }

        public bool AllowToCrouch()
        {
            return true;
        }

        public bool AllowToCrawl()
        {
            return true;
        }

        public bool AllowToStand()
        {
            return true;
        }

        public async UniTask WaitClientTeleportConfirm()
        {
            while (this != null && _isServerWaitingTeleportConfirm)
            {
                await UniTask.Yield();
            }
        }

        public bool IsWaitingClientTeleportConfirm()
        {
            return _isServerWaitingTeleportConfirm;
        }
    }
}
