using Insthync.CameraAndInput;
using Insthync.ManagedUpdating;
using LiteNetLibManager;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Serialization;

namespace MultiplayerARPG
{
    public partial class PlayerCharacterController : BasePlayerCharacterController, IManagedLateUpdate
    {
        public enum PlayerCharacterControllerMode
        {
            PointClick,
            WASD,
            Both,
        }

        public enum TargetActionType
        {
            None,
            ClickActivate,
            Attack,
            UseSkill,
            HoldClickActivate,
            ActionRequested,
            ActionRequestedWithoutAnimationAwaiting,
        }

        [Header("Camera Controls Prefabs")]
        [SerializeField]
        protected FollowCameraControls gameplayCameraPrefab;
        [SerializeField]
        protected FollowCameraControls minimapCameraPrefab;

        [Header("Controller Settings")]
        [SerializeField]
        protected PlayerCharacterControllerMode controllerMode;
        /// External locomotion owns movement/attack input, not camera, HUD,
        /// interaction or skill handling. This is local, never a sync field.
        public bool ExternalMovementInput { get; set; }
        public bool MovementInputBlocked { get; private set; }
        [Tooltip("Set this to `TRUE` to find nearby enemy and follow it to attack while `Controller Mode` is `WASD`")]
        [SerializeField]
        protected bool wasdLockAttackTarget;
        [Tooltip("This will be used to find nearby enemy while `Controller Mode` is `Point Click` or when `Wasd Lock Attack Target` is `TRUE`")]
        [SerializeField]
        [FormerlySerializedAs("lockAttackTargetDistance")]
        protected float distanceToLockActionTarget = 10f;
        [Tooltip("This will be used to clear selected target when character move with WASD keys and far from target")]
        [SerializeField]
        protected float wasdClearTargetDistance = 15f;
        [Tooltip("Set this to TRUE to move to target immediately when clicked on target, if this is FALSE it will not move to target immediately")]
        [SerializeField]
        protected bool pointClickSetTargetImmediately;
        [Tooltip("Set this to TRUE to interrupt casting skill when click on ground to move")]
        [SerializeField]
        protected bool pointClickInterruptCastingSkill;
        [SerializeField]
        protected float turnSmoothSpeed = 10f;
        [Tooltip("The object which will represent where character is moving to")]
        [SerializeField]
        protected GameObject targetObjectPrefab;

        [Header("Destination Indicator Settings")]
        [SerializeField]
        protected bool showDestinationIndicators = true;
        [SerializeField]
        protected Color destinationIndicatorColor = new Color(1f, 0.8f, 0.05f, 1f);
        [SerializeField]
        protected float destinationPathYOffset = 0.08f;
        [SerializeField]
        protected float destinationWaypointSpacing = 1.5f;
        [SerializeField]
        protected float destinationPathRefreshInterval = 0.15f;

        [Header("Building Settings")]
        [SerializeField]
        protected bool buildGridSnap;
        [SerializeField]
        protected Vector3 buildGridOffsets = Vector3.zero;
        [SerializeField]
        protected float buildGridSize = 4f;
        [SerializeField]
        protected bool buildRotationSnap;
        [SerializeField]
        protected float buildRotateAngle = 45f;
        [SerializeField]
        protected float buildRotateSpeed = 200f;

        [Header("Entity Activating Settings")]
        [SerializeField]
        [Tooltip("If this value is `0`, this value will be set as `GameInstance` -> `conversationDistance`")]
        protected float distanceToActivateByActivateKey = 0f;
        [SerializeField]
        [Tooltip("If this value is `0`, this value will be set as `GameInstance` -> `pickUpItemDistance`")]
        protected float distanceToActivateByPickupKey = 0f;
        [SerializeField]
        [Tooltip("This value will being used for distance decreasing in overlap entity functions to make character move a bit closer to target")]
        [Min(0.01f)]
        protected float activateDistanceBuffer = 0.1f;

        [Header("UI Blocking Settings")]
        [SerializeField]
        protected bool uiNotBlockForStandalone = true;
        [SerializeField]
        protected bool uiNotBlockForMobile = true;
        [SerializeField]
        protected bool uiNotBlockForConsole = false;
        [SerializeField]
        protected string[] mobileInputAxisNames = new string[]
        {
            "Horizontal",
            "Vertical",
            "Mouse X",
            "Mouse Y",
            "Mouse ScrollWheel",
        };

        #region Events
        /// <summary>
        /// RelateId (string), AimPosition (AimPosition)
        /// </summary>
        public event System.Action<string, AimPosition> onBeforeUseSkillHotkey;
        /// <summary>
        /// RelateId (string), AimPosition (AimPosition)
        /// </summary>
        public event System.Action<string, AimPosition> onAfterUseSkillHotkey;
        /// <summary>
        /// RelateId (string), AimPosition (AimPosition)
        /// </summary>
        public event System.Action<string, AimPosition> onBeforeUseItemHotkey;
        /// <summary>
        /// RelateId (string), AimPosition (AimPosition)
        /// </summary>
        public event System.Action<string, AimPosition> onAfterUseItemHotkey;
        #endregion

        public byte HotkeyEquipWeaponSet { get; set; }
        public NearbyEntityDetector ActivatableEntityDetector { get; protected set; }
        public NearbyEntityDetector ItemDropEntityDetector { get; protected set; }
        public NearbyEntityDetector EnemyEntityDetector { get; protected set; }
        public IGameplayCameraController CacheGameplayCameraController { get; protected set; }
        public IMinimapCameraController CacheMinimapCameraController { get; protected set; }
        public override Camera MainCamera => CacheGameplayCameraController.Camera;
        public override Transform MainCameraTransform => CacheGameplayCameraController.CameraTransform;
        public override Vector3 AssignedCameraTargetOffset { get; set; }
        public override float AssignedCameraZoomDistance { get; set; }
        public override float AssignedCameraFov { get; set; }
        public override float AssignedCameraNearClipPlane { get; set; }
        public override float AssignedCameraFarClipPlane { get; set; }
        public override float AssignedCameraRotationSpeedScale { get; set; }
        public override bool AssignedEnableWallHitSpring { get; set; }
        public GameObject CacheTargetObject { get; protected set; }
        public override Vector3? Destination => _destination;

        // Input & control states variables
        protected Vector3? _destination;
        protected TargetActionType _previousTargetActionType;
        protected TargetActionType _targetActionType;
        protected TargetActionType _turnToTargetActionType;
        protected Vector3? _turnToTargetPosition = null;
        protected IPhysicFunctions _physicFunctions;
        protected bool _isLeftHandAttacking;
        protected bool _isFollowingTarget;
        protected InputStateManager _activateInput;
        protected InputStateManager _pickupItemInput;
        protected InputStateManager _reloadInput;
        protected InputStateManager _findEnemyInput;
        protected InputStateManager _exitVehicleInput;
        protected InputStateManager _switchEquipWeaponSetInput;
        protected Transform _destinationPathRoot;
        protected Transform _destinationArrow;
        protected TextMesh _destinationDistanceText;
        protected LineRenderer _destinationLineRenderer;
        protected Material _destinationIndicatorMaterial;
        protected Material _destinationPathMaterial;
        protected NavMeshPath _destinationNavMeshPath;
        protected readonly System.Collections.Generic.List<GameObject> _destinationWaypointDots = new System.Collections.Generic.List<GameObject>();
        protected float _destinationPathRefreshCountdown;
        protected float _destinationPathDistance;
        protected Vector3? _lastVisualizedDestination;

        protected override void Awake()
        {
            base.Awake();
            // Initial physic functions
            if (CurrentGameInstance.DimensionType == DimensionType.Dimension3D)
                _physicFunctions = new PhysicFunctions(512);
            else
                _physicFunctions = new PhysicFunctions2D(512);
            // Initial gameplay camera controller
            CacheGameplayCameraController = gameObject.GetOrAddComponent<IGameplayCameraController, DefaultGameplayCameraController>((obj) =>
            {
                DefaultGameplayCameraController castedObj = obj as DefaultGameplayCameraController;
                castedObj.SetData(gameplayCameraPrefab);
            });
            CacheGameplayCameraController.Init(this);
            // Initial minimap camera controller
            CacheMinimapCameraController = gameObject.GetOrAddComponent<IMinimapCameraController, DefaultMinimapCameraController>((obj) =>
            {
                DefaultMinimapCameraController castedObj = obj as DefaultMinimapCameraController;
                castedObj.SetData(minimapCameraPrefab);
            });
            CacheMinimapCameraController.Init(this);
            // Initial build aim controller
            BuildAimController = gameObject.GetOrAddComponent<IBuildAimController, DefaultBuildAimController>((obj) =>
            {
                DefaultBuildAimController castedObj = obj as DefaultBuildAimController;
                castedObj.SetData(buildGridSnap, buildGridOffsets, buildGridSize, buildRotationSnap, buildRotateAngle, buildRotateSpeed);
            });
            BuildAimController.Init();
            // Initial area skill aim controller
            AreaSkillAimController = gameObject.GetOrAddComponent<IAreaSkillAimController, DefaultAreaSkillAimController>();

            _isLeftHandAttacking = false;
            ConstructingBuildingEntity = null;
            _activateInput = new InputStateManager("Activate");
            _pickupItemInput = new InputStateManager("PickUpItem");
            _reloadInput = new InputStateManager("Reload");
            _findEnemyInput = new InputStateManager("FindEnemy");
            _exitVehicleInput = new InputStateManager("ExitVehicle");
            _switchEquipWeaponSetInput = new InputStateManager("SwitchEquipWeaponSet");

            if (targetObjectPrefab != null)
            {
                // Set parent transform to root for the best performance
                CacheTargetObject = Instantiate(targetObjectPrefab);
                CacheTargetObject.SetActive(false);
            }
            SetupDestinationIndicators();
            // Setup activate distance
            if (distanceToActivateByActivateKey <= 0f)
                distanceToActivateByActivateKey = GameInstance.Singleton.conversationDistance;
            if (distanceToActivateByPickupKey <= 0f)
                distanceToActivateByPickupKey = GameInstance.Singleton.pickUpItemDistance;
            GameObject tempGameObject;
            // This entity detector will find for an entities to activate when pressed activate key
            tempGameObject = new GameObject("_ActivatingEntityDetector");
            ActivatableEntityDetector = tempGameObject.AddComponent<NearbyEntityDetector>();
            ActivatableEntityDetector.detectingRadius = distanceToActivateByActivateKey;
            ActivatableEntityDetector.findActivatableEntity = true;
            ActivatableEntityDetector.findHoldActivatableEntity = true;
            // This entity detector will find for an item drop entities to activate when pressed pickup key
            tempGameObject = new GameObject("_ItemDropEntityDetector");
            ItemDropEntityDetector = tempGameObject.AddComponent<NearbyEntityDetector>();
            ItemDropEntityDetector.detectingRadius = distanceToActivateByPickupKey;
            ItemDropEntityDetector.findPickupActivatableEntity = true;
            // This entity detector will 
            tempGameObject = new GameObject("_EnemyEntityDetector");
            EnemyEntityDetector = tempGameObject.AddComponent<NearbyEntityDetector>();
            EnemyEntityDetector.findPlayer = true;
            EnemyEntityDetector.findOnlyAlivePlayers = true;
            EnemyEntityDetector.findPlayerToAttack = true;
            EnemyEntityDetector.findMonster = true;
            EnemyEntityDetector.findOnlyAliveMonsters = true;
            EnemyEntityDetector.findMonsterToAttack = true;
        }

        protected override void Setup(BasePlayerCharacterEntity characterEntity)
        {
            base.Setup(characterEntity);
            CacheGameplayCameraController.Setup(characterEntity);
            CacheMinimapCameraController.Setup(characterEntity);
        }

        protected override void Desetup(BasePlayerCharacterEntity characterEntity)
        {
            base.Desetup(characterEntity);
            CacheGameplayCameraController.Desetup(characterEntity);
            CacheMinimapCameraController.Desetup(characterEntity);
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
            if (CacheTargetObject != null)
                Destroy(CacheTargetObject.gameObject);
            if (_destinationPathRoot != null)
                Destroy(_destinationPathRoot.gameObject);
            if (_destinationIndicatorMaterial != null)
                Destroy(_destinationIndicatorMaterial);
            if (_destinationPathMaterial != null)
                Destroy(_destinationPathMaterial);
            if (ActivatableEntityDetector != null)
                Destroy(ActivatableEntityDetector.gameObject);
            if (ItemDropEntityDetector != null)
                Destroy(ItemDropEntityDetector.gameObject);
            if (EnemyEntityDetector != null)
                Destroy(EnemyEntityDetector.gameObject);
        }

        public override void ManagedUpdate()
        {
            if (PlayingCharacterEntity == null || !PlayingCharacterEntity.IsOwnerClient)
                return;

            if (CacheTargetObject != null)
                CacheTargetObject.gameObject.SetActive(_destination.HasValue);

            if (PlayingCharacterEntity.IsDead() ||
                PlayingCharacterEntity.IsDealing ||
                PlayingCharacterEntity.IsVendingStarted)
            {
                ClearQueueUsingSkill();
                _destination = null;
                _isFollowingTarget = false;
                _previousTargetActionType = TargetActionType.None;
                _targetActionType = TargetActionType.None;
                _turnToTargetActionType = TargetActionType.None;
                CancelBuild();
                UISceneGameplay.SetTargetEntity(null);
            }
            else
            {
                UISceneGameplay.SetTargetEntity(SelectedGameEntity);
            }

            if (_destination.HasValue)
            {
                if (CacheTargetObject != null)
                    CacheTargetObject.transform.position = _destination.Value;
                if (Vector3.Distance(_destination.Value, MovementTransform.position) < StoppingDistance + 0.5f)
                    _destination = null;
            }
            UpdateDestinationIndicators();

            float deltaTime = Time.deltaTime;
            _activateInput.OnUpdate(deltaTime);
            _pickupItemInput.OnUpdate(deltaTime);
            _reloadInput.OnUpdate(deltaTime);
            _findEnemyInput.OnUpdate(deltaTime);
            _exitVehicleInput.OnUpdate(deltaTime);
            _switchEquipWeaponSetInput.OnUpdate(deltaTime);

            UpdateInput();
            if (!ExternalMovementInput)
                UpdateFollowTarget();
            PlayingCharacterEntity.AimPosition = PlayingCharacterEntity.GetAttackAimPosition(ref _isLeftHandAttacking);
            PlayingCharacterEntity.SetSmoothTurnSpeed(turnSmoothSpeed);
        }

        public virtual void ManagedLateUpdate()
        {
            _activateInput.OnLateUpdate();
            _pickupItemInput.OnLateUpdate();
            _reloadInput.OnLateUpdate();
            _findEnemyInput.OnLateUpdate();
            _exitVehicleInput.OnLateUpdate();
            _switchEquipWeaponSetInput.OnLateUpdate();
        }

        public bool TryGetSelectedTargetAsAttackingEntity(out BaseCharacterEntity character)
        {
            character = null;
            if (SelectedGameEntity != null)
            {
                character = SelectedGameEntity as BaseCharacterEntity;
                if (character == null ||
                    character == PlayingCharacterEntity ||
                    !character.CanReceiveDamageFrom(PlayingCharacterEntity.GetInfo()))
                {
                    character = null;
                    return false;
                }
                bool isHiddenFromHost = PlayingCharacterEntity.IsServer && SelectedGameEntity.Identity.IsHideFrom(PlayingCharacterEntity.Identity);
                if (isHiddenFromHost)
                    return false;
                return true;
            }
            return false;
        }

        public bool TryGetAttackingEntity<T>(out T entity)
            where T : class, IDamageableEntity
        {
            if (!TryGetDoActionEntity(out entity, TargetActionType.Attack))
                return false;
            if (entity.Entity == PlayingCharacterEntity.Entity || !entity.CanReceiveDamageFrom(PlayingCharacterEntity.GetInfo()))
            {
                entity = null;
                return false;
            }
            return true;
        }

        public bool TryGetUsingSkillEntity<T>(out T entity)
            where T : class, IDamageableEntity
        {
            if (!TryGetDoActionEntity(out entity, TargetActionType.UseSkill))
                return false;
            if (_queueUsingSkill.skill == null)
            {
                entity = null;
                return false;
            }
            return true;
        }

        public bool TryGetDoActionEntity<T>(out T entity, TargetActionType actionType = TargetActionType.ClickActivate)
            where T : class, ITargetableEntity
        {
            entity = default;
            if (_targetActionType != actionType)
                return false;
            if (TargetEntity == null)
                return false;
            entity = TargetEntity as T;
            if (entity.IsNull())
                return false;
            if (PlayingCharacterEntity.IsServer)
            {
                bool isHiddenFromHost;
                isHiddenFromHost = entity.EntityGameObject.TryGetComponent(out LiteNetLibIdentity identity) && identity.IsHideFrom(PlayingCharacterEntity.Identity);
                if (isHiddenFromHost)
                    return false;
            }
            return true;
        }

        public void GetAttackDistanceAndFov(bool isLeftHand, out float attackDistance, out float attackFov)
        {
            attackDistance = PlayingCharacterEntity.GetAttackDistance(isLeftHand);
            attackFov = PlayingCharacterEntity.GetAttackFov(isLeftHand);
            attackDistance -= PlayingCharacterEntity.StoppingDistance;
        }

        public void GetUseSkillDistanceAndFov(bool isLeftHand, out float castDistance, out float castFov)
        {
            castDistance = CurrentGameInstance.conversationDistance;
            castFov = 360f;
            if (_queueUsingSkill.skill != null)
            {
                // If skill is attack skill, set distance and fov by skill
                castDistance = _queueUsingSkill.skill.GetCastDistance(PlayingCharacterEntity, _queueUsingSkill.level, isLeftHand);
                castFov = _queueUsingSkill.skill.GetCastFov(PlayingCharacterEntity, _queueUsingSkill.level, isLeftHand);
            }
            castDistance -= PlayingCharacterEntity.StoppingDistance;
        }

        public Vector3 GetMoveDirection(float horizontalInput, float verticalInput)
        {
            Vector3 moveDirection = Vector3.zero;
            switch (CurrentGameInstance.DimensionType)
            {
                case DimensionType.Dimension3D:
                    Vector3 forward = CacheGameplayCameraController.CameraTransform.forward;
                    Vector3 right = CacheGameplayCameraController.CameraTransform.right;
                    forward.y = 0f;
                    right.y = 0f;
                    forward.Normalize();
                    right.Normalize();
                    moveDirection += forward * verticalInput;
                    moveDirection += right * horizontalInput;
                    // normalize input if it exceeds 1 in combined length:
                    if (moveDirection.sqrMagnitude > 1)
                        moveDirection.Normalize();
                    break;
                case DimensionType.Dimension2D:
                    moveDirection = new Vector2(horizontalInput, verticalInput);
                    break;
            }
            return moveDirection;
        }

        public bool RequestAttack()
        {
            // Switching right/left/right/left...
            WeaponHandlingState weaponHandlingState = GetWeaponHandlingState(_isLeftHandAttacking);
            if (PlayingCharacterEntity.Attack(ref weaponHandlingState))
            {
                _isLeftHandAttacking = weaponHandlingState.Has(WeaponHandlingState.IsLeftHand);
                _isLeftHandAttacking = !_isLeftHandAttacking;
                return true;
            }
            return false;
        }

        public bool RequestUsePendingSkill()
        {
            if (_queueUsingSkill.skill != null &&
                !PlayingCharacterEntity.IsPlayingActionAnimation() &&
                !PlayingCharacterEntity.IsAttacking &&
                !PlayingCharacterEntity.IsUsingSkill)
            {
                WeaponHandlingState weaponHandlingState = GetWeaponHandlingState(_isLeftHandAttacking);
                bool requested = false;
                if (_queueUsingSkill.itemIndex >= 0)
                {
                    if (PlayingCharacterEntity.UseSkillItem(_queueUsingSkill.itemIndex, weaponHandlingState, SelectedGameEntityObjectId, _queueUsingSkill.aimPosition))
                    {
                        _isLeftHandAttacking = weaponHandlingState.Has(WeaponHandlingState.IsLeftHand);
                        _isLeftHandAttacking = !_isLeftHandAttacking;
                        requested = true;
                    }
                }
                else
                {
                    if (PlayingCharacterEntity.UseSkill(_queueUsingSkill.skill.DataId, weaponHandlingState, SelectedGameEntityObjectId, _queueUsingSkill.aimPosition))
                    {
                        _isLeftHandAttacking = weaponHandlingState.Has(WeaponHandlingState.IsLeftHand);
                        _isLeftHandAttacking = !_isLeftHandAttacking;
                        requested = true;
                    }
                }
                ClearQueueUsingSkill();
                return requested;
            }

            return false;
        }

        public override bool ShouldShowActivateButtons()
        {
            if (ActivatableEntityDetector.activatableEntities.Count > 0)
            {
                IActivatableEntity activatable;
                for (int i = 0; i < ActivatableEntityDetector.activatableEntities.Count; ++i)
                {
                    activatable = ActivatableEntityDetector.activatableEntities[i];
                    if (activatable.CanActivate())
                        return true;
                }
            }
            return false;
        }

        public override bool ShouldShowHoldActivateButtons()
        {
            if (ActivatableEntityDetector.holdActivatableEntities.Count > 0)
            {
                IHoldActivatableEntity activatable;
                for (int i = 0; i < ActivatableEntityDetector.holdActivatableEntities.Count; ++i)
                {
                    activatable = ActivatableEntityDetector.holdActivatableEntities[i];
                    if (activatable.CanHoldActivate())
                        return true;
                }
            }
            return false;
        }

        public override bool ShouldShowPickUpButtons()
        {
            if (ItemDropEntityDetector.pickupActivatableEntities.Count > 0)
            {
                IPickupActivatableEntity activatable;
                for (int i = 0; i < ItemDropEntityDetector.pickupActivatableEntities.Count; ++i)
                {
                    activatable = ItemDropEntityDetector.pickupActivatableEntities[i];
                    if (activatable.CanPickupActivate())
                        return true;
                }
            }
            return false;
        }

        public WeaponHandlingState GetWeaponHandlingState(bool isLeftHand)
        {
            WeaponHandlingState weaponHandlingState = WeaponHandlingState.None;
            if (isLeftHand)
                weaponHandlingState |= WeaponHandlingState.IsLeftHand;
            return weaponHandlingState;
        }

        protected virtual void SetupDestinationIndicators()
        {
            if (!showDestinationIndicators)
                return;

            _destinationNavMeshPath = new NavMeshPath();
            _destinationIndicatorMaterial = CreateDestinationMaterial(destinationIndicatorColor);
            _destinationPathMaterial = CreateDestinationMaterial(new Color(destinationIndicatorColor.r, destinationIndicatorColor.g, destinationIndicatorColor.b, 0.8f));

            if (CacheTargetObject == null)
            {
                CacheTargetObject = new GameObject("TargetObject");
                CacheTargetObject.SetActive(false);
            }

            HideFlatTargetObjectRenderers();
            CreateDestinationArrow();
            CreateDestinationDistanceText();
            CreateDestinationPathRenderer();
        }

        protected virtual Material CreateDestinationMaterial(Color color)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null)
                shader = Shader.Find("Unlit/Color");
            if (shader == null)
                shader = Shader.Find("Sprites/Default");

            Material material = new Material(shader);
            if (material.HasProperty("_BaseColor"))
                material.SetColor("_BaseColor", color);
            if (material.HasProperty("_Color"))
                material.SetColor("_Color", color);
            return material;
        }

        protected virtual void HideFlatTargetObjectRenderers()
        {
            if (CacheTargetObject == null)
                return;

            Projector[] projectors = CacheTargetObject.GetComponentsInChildren<Projector>(true);
            for (int i = 0; i < projectors.Length; ++i)
                projectors[i].enabled = false;

            SpriteRenderer[] spriteRenderers = CacheTargetObject.GetComponentsInChildren<SpriteRenderer>(true);
            for (int i = 0; i < spriteRenderers.Length; ++i)
                spriteRenderers[i].enabled = false;
        }

        protected virtual void CreateDestinationArrow()
        {
            GameObject arrowRoot = new GameObject("_DestinationArrow");
            arrowRoot.transform.SetParent(CacheTargetObject.transform, false);
            arrowRoot.transform.localPosition = Vector3.zero;
            arrowRoot.transform.localRotation = Quaternion.identity;
            arrowRoot.transform.localScale = Vector3.one;
            _destinationArrow = arrowRoot.transform;

            GameObject cone = new GameObject("Cone", typeof(MeshFilter), typeof(MeshRenderer));
            cone.transform.SetParent(_destinationArrow, false);
            cone.GetComponent<MeshFilter>().sharedMesh = CreateDownArrowConeMesh(0.16f, 0.5f, 24);
            cone.GetComponent<MeshRenderer>().sharedMaterial = _destinationIndicatorMaterial;

            GameObject shaft = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            shaft.name = "Shaft";
            shaft.transform.SetParent(_destinationArrow, false);
            shaft.transform.localPosition = new Vector3(0f, 0.72f, 0f);
            shaft.transform.localScale = new Vector3(0.04f, 0.18f, 0.04f);
            shaft.GetComponent<MeshRenderer>().sharedMaterial = _destinationIndicatorMaterial;
            Collider shaftCollider = shaft.GetComponent<Collider>();
            if (shaftCollider != null)
                Destroy(shaftCollider);
        }

        protected virtual Mesh CreateDownArrowConeMesh(float radius, float height, int segments)
        {
            Mesh mesh = new Mesh();
            Vector3[] vertices = new Vector3[segments + 2];
            int[] triangles = new int[segments * 6];
            vertices[0] = new Vector3(0f, destinationPathYOffset + 0.02f, 0f);
            vertices[segments + 1] = new Vector3(0f, height, 0f);
            for (int i = 0; i < segments; ++i)
            {
                float angle = (Mathf.PI * 2f * i) / segments;
                vertices[i + 1] = new Vector3(Mathf.Cos(angle) * radius, height, Mathf.Sin(angle) * radius);
            }

            int triangleIndex = 0;
            for (int i = 0; i < segments; ++i)
            {
                int current = i + 1;
                int next = ((i + 1) % segments) + 1;
                triangles[triangleIndex++] = 0;
                triangles[triangleIndex++] = next;
                triangles[triangleIndex++] = current;
                triangles[triangleIndex++] = segments + 1;
                triangles[triangleIndex++] = current;
                triangles[triangleIndex++] = next;
            }

            mesh.vertices = vertices;
            mesh.triangles = triangles;
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        protected virtual void CreateDestinationDistanceText()
        {
            GameObject textObject = new GameObject("_DestinationDistance", typeof(TextMesh));
            textObject.transform.SetParent(CacheTargetObject.transform, false);
            textObject.transform.localPosition = new Vector3(0f, 1.1f, 0f);
            _destinationDistanceText = textObject.GetComponent<TextMesh>();
            _destinationDistanceText.anchor = TextAnchor.MiddleCenter;
            _destinationDistanceText.alignment = TextAlignment.Center;
            _destinationDistanceText.characterSize = 0.05f;
            _destinationDistanceText.fontSize = 48;
            _destinationDistanceText.color = Color.white;
            _destinationDistanceText.text = string.Empty;
        }

        protected virtual void CreateDestinationPathRenderer()
        {
            _destinationPathRoot = new GameObject("_DestinationPath").transform;
            _destinationLineRenderer = _destinationPathRoot.gameObject.AddComponent<LineRenderer>();
            _destinationLineRenderer.sharedMaterial = _destinationPathMaterial;
            _destinationLineRenderer.startColor = destinationIndicatorColor;
            _destinationLineRenderer.endColor = destinationIndicatorColor;
            _destinationLineRenderer.startWidth = 0.04f;
            _destinationLineRenderer.endWidth = 0.04f;
            _destinationLineRenderer.numCapVertices = 2;
            _destinationLineRenderer.numCornerVertices = 2;
            _destinationLineRenderer.useWorldSpace = true;
            _destinationLineRenderer.positionCount = 0;
            _destinationPathRoot.gameObject.SetActive(false);
        }

        protected virtual void UpdateDestinationIndicators()
        {
            if (!showDestinationIndicators)
                return;

            bool hasDestination = _destination.HasValue && PlayingCharacterEntity != null;
            if (CacheTargetObject != null && CacheTargetObject.activeSelf != hasDestination)
                CacheTargetObject.SetActive(hasDestination);
            if (_destinationPathRoot != null && _destinationPathRoot.gameObject.activeSelf != hasDestination)
                _destinationPathRoot.gameObject.SetActive(hasDestination);

            if (!hasDestination)
            {
                _lastVisualizedDestination = null;
                _destinationPathRefreshCountdown = 0f;
                if (_destinationLineRenderer != null)
                    _destinationLineRenderer.positionCount = 0;
                SetWaypointDotCount(0);
                return;
            }

            Vector3 destination = _destination.Value;
            if (CacheTargetObject != null)
                CacheTargetObject.transform.position = destination;

            _destinationPathRefreshCountdown -= Time.deltaTime;
            if (!_lastVisualizedDestination.HasValue ||
                Vector3.Distance(_lastVisualizedDestination.Value, destination) > 0.05f ||
                _destinationPathRefreshCountdown <= 0f)
            {
                RebuildDestinationPath(destination);
                _lastVisualizedDestination = destination;
                _destinationPathRefreshCountdown = destinationPathRefreshInterval;
            }

            UpdateDestinationDistanceText();
        }

        protected virtual void RebuildDestinationPath(Vector3 destination)
        {
            Vector3 start = MovementTransform.position;
            Vector3[] corners = new Vector3[] { start, destination };
            if (CurrentGameInstance.DimensionType == DimensionType.Dimension3D &&
                NavMesh.CalculatePath(start, destination, NavMesh.AllAreas, _destinationNavMeshPath) &&
                _destinationNavMeshPath.status != NavMeshPathStatus.PathInvalid &&
                _destinationNavMeshPath.corners.Length > 1)
            {
                corners = _destinationNavMeshPath.corners;
            }

            _destinationPathDistance = CalculatePathDistance(corners);
            UpdateLineRenderer(corners);
            UpdateWaypointDots(corners);
        }

        protected virtual float CalculatePathDistance(Vector3[] corners)
        {
            float distance = 0f;
            for (int i = 1; i < corners.Length; ++i)
                distance += Vector3.Distance(corners[i - 1], corners[i]);
            return distance;
        }

        protected virtual void UpdateLineRenderer(Vector3[] corners)
        {
            if (_destinationLineRenderer == null)
                return;

            _destinationLineRenderer.positionCount = corners.Length;
            for (int i = 0; i < corners.Length; ++i)
                _destinationLineRenderer.SetPosition(i, GetDestinationIndicatorPosition(corners[i]));
        }

        protected virtual void UpdateWaypointDots(Vector3[] corners)
        {
            System.Collections.Generic.List<Vector3> positions = new System.Collections.Generic.List<Vector3>();
            float nextDistance = destinationWaypointSpacing;
            float walkedDistance = 0f;
            for (int i = 1; i < corners.Length; ++i)
            {
                Vector3 from = corners[i - 1];
                Vector3 to = corners[i];
                float segmentLength = Vector3.Distance(from, to);
                if (segmentLength <= 0.01f)
                    continue;
                while (walkedDistance + segmentLength >= nextDistance)
                {
                    float t = (nextDistance - walkedDistance) / segmentLength;
                    positions.Add(Vector3.Lerp(from, to, t));
                    nextDistance += destinationWaypointSpacing;
                }
                walkedDistance += segmentLength;
            }

            SetWaypointDotCount(positions.Count);
            for (int i = 0; i < positions.Count; ++i)
            {
                GameObject dot = _destinationWaypointDots[i];
                dot.transform.position = GetDestinationIndicatorPosition(positions[i]);
                dot.SetActive(true);
            }
        }

        protected virtual Vector3 GetDestinationIndicatorPosition(Vector3 position)
        {
            position.y += destinationPathYOffset;
            return position;
        }

        protected virtual void SetWaypointDotCount(int count)
        {
            while (_destinationWaypointDots.Count < count)
                _destinationWaypointDots.Add(CreateWaypointDot());

            for (int i = 0; i < _destinationWaypointDots.Count; ++i)
                _destinationWaypointDots[i].SetActive(i < count);
        }

        protected virtual GameObject CreateWaypointDot()
        {
            GameObject dot = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            dot.name = "_DestinationWaypointDot";
            dot.transform.SetParent(_destinationPathRoot, true);
            dot.transform.localScale = Vector3.one * 0.12f;
            dot.GetComponent<MeshRenderer>().sharedMaterial = _destinationIndicatorMaterial;
            Collider dotCollider = dot.GetComponent<Collider>();
            if (dotCollider != null)
                Destroy(dotCollider);
            return dot;
        }

        protected virtual void UpdateDestinationDistanceText()
        {
            if (_destinationDistanceText == null)
                return;

            _destinationDistanceText.text = Mathf.Max(0, Mathf.CeilToInt(_destinationPathDistance)) + "m";
            Transform cameraTransform = CacheGameplayCameraController != null ? CacheGameplayCameraController.CameraTransform : null;
            if (cameraTransform != null)
                _destinationDistanceText.transform.rotation = Quaternion.LookRotation(_destinationDistanceText.transform.position - cameraTransform.position, Vector3.up);
        }
    }
}
