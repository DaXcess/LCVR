using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using GameNetcodeStuff;
using HarmonyLib;
using LCVR.Input;
using LCVR.Managers;
using LCVR.Patches;
using LCVR.Player;
using LCVR.UI;
using UnityEngine;
using UnityEngine.XR;
using Object = UnityEngine.Object;

namespace LCVR.Physics.Interactions;

internal class LadderClimbing(VRPlayer vrPlayer, Transform origin, Transform head, CharacterController controller)
{
    private const int INTERACT_TRIGGER_MASK = 1 << 9;
    private const float GRAB_RADIUS = 0.22f;
    private const float MAX_HOLD_REACH = 2f;
    private const float MAX_BODY_REACH = 1.45f;
    private const float MAX_CLIMB_SPEED = 4f;
    private const float MAX_TRACKING_STEP = 0.45f;
    private const float MIN_FLING_PULL_SPEED = 1.35f;
    internal const float MAX_FLING_SPEED = 8.5f;
    private const float FLING_MULTIPLIER = 3.6f;
    private const float FLING_VELOCITY_SMOOTHING = 0.025f;
    private const float FLING_RELEASE_DECAY = 0.07f;
    private const float FLING_INPUT_DEADZONE = 0.18f;
    private const float MAX_RELEASE_FRAME_TIME = 0.1f;
    private const float TOP_PULL_DISTANCE = 0.16f;
    private const float SOUND_STEP_DISTANCE = 0.65f;
    private const float SOUND_INTERVAL = 0.28f;

    private readonly Collider[] colliderPool = new Collider[16];

    private InteractTrigger ladder;
    private BoxCollider grabVolume;
    private Grip leftGrip;
    private Grip rightGrip;
    private Grip drivingGrip;
    private Vector3 lastHandPosition;
    private Vector3 bodyPositionInLadder;
    private float climbVelocity;
    private float topPull;
    private InteractTrigger flingLadder;
    private Vector3 flingPosition;
    private Vector3 descentReturnPosition;
    private Quaternion descentReturnRotation;
    private float descentTurnAngle;
    private float facingSign;
    private PlayAudioAnimationEvent ladderAudio;
    private float soundDistance;
    private float soundCooldown;

    private PlayerControllerB PlayerController => vrPlayer.PlayerController;

    public bool IsClimbing => ladder is not null;
    public bool IsWaitingForGrip => IsClimbing && drivingGrip == null;
    public bool IsFlinging => flingLadder && PlayerController.fallValue > 0f;

    public bool IsUsingLadder(InteractTrigger trigger)
    {
        return ReferenceEquals(ladder, trigger);
    }

    public bool UsesPhysicalLadder(InteractTrigger trigger)
    {
        return !Plugin.Config.DisableLadderInteraction.Value && !PlayerController.isPlayerDead &&
               TryGetLadderCollider(trigger, out _);
    }

    public bool CanOfferDescent(InteractTrigger trigger)
    {
        return TryGetDescentPosition(trigger, out _, out _, out _);
    }

    public bool TryInteract(InteractTrigger trigger)
    {
        var isPhysicalLadder = UsesPhysicalLadder(trigger);
        if (!IsClimbing && isPhysicalLadder && TryBeginDescent(trigger))
        {
            var camera = VRSession.Instance.MainCamera.transform;
            var offset = camera.forward - Vector3.up * 0.22f;
            PopupText.Create(camera, offset, "Grip the ladder");
            return true;
        }

        if (TryGrab(vrPlayer.RightHandInteractor))
            return true;

        if (!IsClimbing)
            return isPhysicalLadder;

        if (IsWaitingForGrip)
            CancelDescent();

        return true;
    }

    private bool TryBeginDescent(InteractTrigger trigger)
    {
        if (!TryGetDescentPosition(trigger, out var box, out var mount, out var yaw))
            return false;

        var body = PlayerController.transform;
        descentReturnPosition = box.transform.InverseTransformPoint(body.position);
        descentReturnRotation = Quaternion.Inverse(box.transform.rotation) * body.rotation;
        descentTurnAngle = yaw;
        MoveForDescent(mount, yaw);
        BeginClimb(trigger, box);
        trigger.onInteractEarly?.Invoke(null);

        return true;
    }

    private void CancelDescent()
    {
        if (!IsWaitingForGrip || !CanStayOnLadder())
            return;

        var destination = grabVolume.transform.TransformPoint(descentReturnPosition);
        var mask = StartOfRound.Instance.collidersAndRoomMaskAndDefault;
        if (!LadderGeometry.CanReturnToLedge(controller, destination, mask))
            return;

        MoveForDescent(destination, -descentTurnAngle);
        var returnRotation = grabVolume.transform.rotation * descentReturnRotation;
        PlayerController.transform.rotation = Quaternion.Euler(0f, returnRotation.eulerAngles.y, 0f);
        Stop();
    }

    private void MoveForDescent(Vector3 destination, float yaw)
    {
        var offset = destination - PlayerController.transform.position;
        PlayerController.TeleportPlayer(destination, allowInteractTrigger: true);
        origin.position += offset;
        vrPlayer.RotateForLadder(yaw);
    }

    public bool TryGrab(VRInteractor hand)
    {
        if (!CanUseHands() || !CanUseHand(hand, ladder) || hand.InteractAction?.IsPressed() != true ||
            !TryGetHandPose(hand, out var position, out var rotation) || (hand.IsRightHand ? rightGrip : leftGrip) != null)
            return false;

        if (IsClimbing && !CanStayOnLadder())
            return false;

        var handTarget = hand.TrackedController;
        var targetPosition = origin.TransformPoint(position +
            rotation * Vector3.Scale(handTarget.localPosition, handTarget.parent.localScale));

        BoxCollider box;
        InteractTrigger trigger;
        Vector3 contact;
        if (IsClimbing)
        {
            box = grabVolume;
            trigger = ladder;
            if (!TryGetContact(box, targetPosition, out contact))
                return false;
        }
        else
        {
            if (PlayerController.inSpecialInteractAnimation || PlayerController.isClimbingLadder ||
                !TryFindLadder(hand, targetPosition, out box, out trigger, out contact))
                return false;
        }

        var anchor = new GameObject("VR Ladder Grip").transform;
        anchor.SetParent(box.transform, false);
        anchor.SetPositionAndRotation(contact, origin.rotation * rotation * handTarget.localRotation);
        var grip = new Grip(hand, anchor);

        var firstGrip = !IsClimbing;
        if (firstGrip)
            BeginClimb(trigger, box);
        if (hand.IsRightHand)
            rightGrip = grip;
        else
            leftGrip = grip;
        drivingGrip = grip;
        lastHandPosition = position;
        climbVelocity = 0f;

        hand.SnapTo(anchor);
        hand.FingerCurler.ForceFist(true);
        hand.Vibrate(0.05f, 0.35f);

        var audio = GetLadderAudio();
        if (audio && audio.audioToPlay && audio.randomClips is { Length: > 0 })
            audio.PlayAudio1RandomClip();

        if (firstGrip)
            trigger.onInteractEarly?.Invoke(null);

        return true;
    }

    private void BeginClimb(InteractTrigger trigger, BoxCollider box)
    {
        flingLadder = null;
        ladder = trigger;
        grabVolume = box;
        bodyPositionInLadder = box.transform.InverseTransformPoint(PlayerController.transform.position);
        var side = bodyPositionInLadder.z - box.center.z;
        if (Mathf.Abs(side) < 0.05f && trigger.ladderHorizontalPosition)
            side = box.transform.InverseTransformPoint(trigger.ladderHorizontalPosition.position).z - box.center.z;
        facingSign = side >= 0f ? -1f : 1f;
        AlignBody();
        ladder.usingLadder = true;
        PlayerController.inSpecialInteractAnimation = true;
        PlayerController.currentTriggerInAnimationWith = ladder;
        PlayerController.ResetFallGravity();
        SyncClimbState(true);
    }

    public void Update(float deltaTime)
    {
        if (!IsClimbing)
        {
            UpdateFling();
            return;
        }

        var forces = PlayerController.externalForces + PlayerController.externalForceAutoFade;
        if (!CanStayOnLadder() || forces.sqrMagnitude > 64f)
        {
            Stop();
            return;
        }

        AlignBody();
        PlayerController.externalForces = Vector3.zero;
        PlayerController.externalForceAutoFade = Vector3.Lerp(PlayerController.externalForceAutoFade, Vector3.zero, 5f * deltaTime);

        var body = PlayerController.transform;
        var carry = grabVolume.transform.TransformPoint(bodyPositionInLadder) - body.position;
        if (carry.sqrMagnitude > MAX_BODY_REACH * MAX_BODY_REACH)
        {
            Stop();
            return;
        }
        if (IsWaitingForGrip)
        {
            if (carry.sqrMagnitude > 0.0000001f)
                controller.Move(carry);
            return;
        }

        var previousGrip = drivingGrip;
        var wasRightHand = previousGrip == rightGrip;
        var leftReleased = UpdateGrip(ref leftGrip, out var leftPosition);
        var rightReleased = UpdateGrip(ref rightGrip, out var rightPosition);
        var released = wasRightHand ? rightReleased : leftReleased;
        var handPosition = wasRightHand ? rightPosition : leftPosition;

        if (previousGrip != leftGrip && previousGrip != rightGrip)
        {
            var remaining = rightGrip ?? leftGrip;
            if (remaining == null && !released)
            {
                Stop();
                return;
            }

            if (remaining != null)
            {
                drivingGrip = remaining;
                handPosition = rightGrip != null ? rightPosition : leftPosition;
                lastHandPosition = handPosition;
                climbVelocity = 0f;
                released = false;
            }
        }

        var handDelta = handPosition - lastHandPosition;
        lastHandPosition = handPosition;
        if (handDelta.sqrMagnitude > MAX_TRACKING_STEP * MAX_TRACKING_STEP)
        {
            Stop();
            return;
        }

        if (deltaTime <= 0f || (released && deltaTime > MAX_RELEASE_FRAME_TIME))
        {
            if (released)
                Stop();
            return;
        }

        var positionBeforeCarry = body.position;
        if (carry.sqrMagnitude > 0.0000001f)
            controller.Move(carry);

        var handMovement = GetClimbDisplacement(origin.TransformVector(handDelta), deltaTime);
        var start = body.position;
        if (handMovement.sqrMagnitude > 0.0000001f)
            controller.Move(handMovement);

        bodyPositionInLadder = grabVolume.transform.InverseTransformPoint(body.position);
        var climbMovement = body.position - start;
        UpdateClimbVelocity(handMovement.y, climbMovement.y, deltaTime, released);
        UpdateClimbAudio(climbMovement.y, deltaTime);

        if (released)
        {
            Stop(controller.isGrounded ? 0f : GetFlingSpeed(climbVelocity));
            return;
        }

        topPull = Mathf.Clamp(topPull + climbMovement.y, 0f, TOP_PULL_DISTANCE);
        var headHeight = head.position.y + body.position.y - positionBeforeCarry.y;
        if (topPull >= TOP_PULL_DISTANCE && handMovement.y > 0.001f && climbMovement.y > 0.001f &&
            LadderGeometry.TryGetLanding(controller, ladder.topOfLadderPosition.position, headHeight,
                StartOfRound.Instance.collidersAndRoomMaskAndDefault, out var landing))
        {
            PlayerController.TeleportPlayer(landing, allowInteractTrigger: true);
            Stop(reachedTop: true);
        }
    }

    private static Vector3 GetClimbDisplacement(Vector3 handDelta, float deltaTime)
    {
        var maxDistance = MAX_CLIMB_SPEED * Mathf.Min(deltaTime, 0.05f);
        return Vector3.ClampMagnitude(-handDelta, maxDistance);
    }

    private void AlignBody()
    {
        var direction = Vector3.ProjectOnPlane(grabVolume.transform.forward * facingSign, Vector3.up);
        PlayerController.transform.rotation = Quaternion.LookRotation(direction, Vector3.up);
    }

    private void UpdateClimbVelocity(float requestedMovement, float actualMovement, float deltaTime, bool released)
    {
        var deadzone = Mathf.Max(0.001f, FLING_INPUT_DEADZONE * deltaTime);
        var pullingUp = requestedMovement > deadzone;
        if (requestedMovement < -deadzone || (pullingUp && actualMovement <= 0.001f))
        {
            climbVelocity = 0f;
            return;
        }

        if (released && !pullingUp)
            return;

        var velocity = pullingUp ? actualMovement / deltaTime : 0f;
        var smoothing = pullingUp ? FLING_VELOCITY_SMOOTHING : FLING_RELEASE_DECAY;
        climbVelocity = Mathf.Lerp(climbVelocity, velocity, 1f - Mathf.Exp(-deltaTime / smoothing));
    }

    private static float GetFlingSpeed(float pullSpeed)
    {
        return Mathf.Clamp((pullSpeed - MIN_FLING_PULL_SPEED) * FLING_MULTIPLIER, 0f, MAX_FLING_SPEED);
    }

    private void UpdateFling()
    {
        if (!flingLadder)
            return;

        var position = PlayerController.transform.position;
        var movement = position - flingPosition;
        flingPosition = position;

        if (!IsFlinging || !CanUseHands() || PlayerController.inSpecialInteractAnimation || controller.isGrounded ||
            (controller.collisionFlags & CollisionFlags.Above) != 0 || !flingLadder.isActiveAndEnabled ||
            !flingLadder.interactable || !flingLadder.topOfLadderPosition ||
            movement.sqrMagnitude > MAX_BODY_REACH * MAX_BODY_REACH)
        {
            flingLadder = null;
            return;
        }

        if (movement.y <= 0.001f ||
            !LadderGeometry.TryGetLanding(controller, flingLadder.topOfLadderPosition.position, head.position.y + movement.y,
                StartOfRound.Instance.collidersAndRoomMaskAndDefault, out var landing))
            return;

        flingLadder = null;
        PlayerController.TeleportPlayer(landing, allowInteractTrigger: true);
        PlayerController.ResetFallGravity();
        PlayerController.isFallingNoJump = false;
    }

    private void UpdateClimbAudio(float verticalMovement, float deltaTime)
    {
        soundCooldown = Mathf.Max(0f, soundCooldown - deltaTime);
        if (Mathf.Abs(verticalMovement) < 0.001f)
            return;

        soundDistance = Mathf.Clamp(soundDistance + verticalMovement, -SOUND_STEP_DISTANCE, SOUND_STEP_DISTANCE);
        if (Mathf.Abs(soundDistance) < SOUND_STEP_DISTANCE || soundCooldown > 0f)
            return;

        var audio = GetLadderAudio();
        if (!audio || !audio.audioToPlayB || audio.randomClips2 is not { Length: > 0 })
            return;

        soundDistance = 0f;
        soundCooldown = SOUND_INTERVAL;
        audio.PlayAudio2RandomClip();
    }

    private PlayAudioAnimationEvent GetLadderAudio()
    {
        if (!ladderAudio && PlayerController.playerBodyAnimator)
            ladderAudio = PlayerController.playerBodyAnimator.GetComponent<PlayAudioAnimationEvent>();

        return ladderAudio;
    }

    public (Vector3 position, Vector3 eulers) GetHandPose(Transform tracked, Transform target, bool rightHand)
    {
        var grip = rightHand ? rightGrip : leftGrip;
        if (grip == null || !grip.Anchor)
            return (tracked.localPosition, tracked.localEulerAngles);
        var rotation = Quaternion.Inverse(origin.rotation) * grip.Anchor.rotation * Quaternion.Inverse(target.localRotation);
        var position = origin.InverseTransformPoint(grip.Anchor.position) - rotation * target.localPosition;
        return (position, rotation.eulerAngles);
    }

    public void Stop(float releaseSpeed = 0f, bool reachedTop = false)
    {
        flingLadder = null;
        if (!IsClimbing)
            return;

        var trigger = ladder;
        drivingGrip = null;
        ladder = null;
        grabVolume = null;
        climbVelocity = 0f;
        topPull = 0f;
        soundDistance = 0f;
        soundCooldown = 0f;
        Release(ref leftGrip);
        Release(ref rightGrip);

        if (trigger)
            trigger.usingLadder = false;
        if (!PlayerController || !ReferenceEquals(PlayerController.currentTriggerInAnimationWith, trigger))
            return;

        PlayerController.currentTriggerInAnimationWith = null;
        PlayerController.inSpecialInteractAnimation = false;
        PlayerController.ResetFallGravity();
        if (releaseSpeed > 0f)
        {
            flingLadder = trigger;
            flingPosition = PlayerController.transform.position;
            PlayerController.fallValue = PlayerController.fallValueUncapped = releaseSpeed;
            PlayerController.isFallingNoJump = true;
        }

        SyncClimbState(false);

        if (trigger)
        {
            if (!reachedTop)
                trigger.onCancelAnimation?.Invoke(PlayerController);
            trigger.onInteract?.Invoke(null);
        }
    }

    private void SyncClimbState(bool climbing)
    {
        if (PlayerController.IsOwner && PlayerController.IsSpawned && !PlayerController.isTestingPlayer)
            PlayerController.UpdateSpecialAnimationValue(climbing, (short)PlayerController.transform.localEulerAngles.y, climbingLadder: climbing);
    }

    private bool CanUseHands()
    {
        var round = StartOfRound.Instance;
        var buildMode = ShipBuildModeManager.Instance;
        var player = PlayerController;
        return vrPlayer.isActiveAndEnabled && !Plugin.Config.DisableLadderInteraction.Value && round &&
               ((player.IsOwner && player.isPlayerControlled && (!player.IsServer || player.isHostPlayerObject)) ||
                player.isTestingPlayer) &&
               controller.enabled && !player.isPlayerDead && !player.isFreeCamera && !player.inSpecialMenu &&
               player.quickMenuManager && !player.quickMenuManager.isMenuOpen && !player.isTypingChat &&
               !player.disableInteract && !player.disableMoveInput && !player.inTerminalMenu &&
               !player.inShockingMinigame && !player.inAnimationWithEnemy &&
               !player.jetpackControls && !player.disablingJetpackControls && !player.isInHangarShipRoom &&
               !player.isGrabbingObjectAnimation && !player.throwingObject && !player.IsInspectingItem &&
               !player.twoHanded && player.sinkingValue <= 0.73f &&
               !round.newGameIsLoading && !round.firingPlayersCutsceneRunning && !round.suckingPlayersOutOfShip &&
               buildMode && !buildMode.InBuildMode;
    }

    private bool CanUseHand(VRInteractor hand, InteractTrigger trigger)
    {
        return hand && hand.isActiveAndEnabled && hand.TrackedController && !hand.isHeld &&
               (!PlayerController.isHoldingObject || (!hand.IsRightHand && (!trigger || trigger.oneHandedItemAllowed)));
    }

    private bool TryGetDescentPosition(InteractTrigger trigger, out BoxCollider box, out Vector3 mount, out float yaw)
    {
        box = null;
        mount = default;
        yaw = 0f;
        if (!CanUseHands() || IsClimbing || PlayerController.inSpecialInteractAnimation ||
            PlayerController.isClimbingLadder || !TryGetLadderCollider(trigger, out box) ||
            !box.enabled || !trigger.isActiveAndEnabled || !trigger.interactable || trigger.usingLadder ||
            trigger.isPlayingSpecialAnimation || (trigger.interactCooldown && trigger.currentCooldownValue >= 0f) ||
            (!CanUseHand(vrPlayer.LeftHandInteractor, trigger) && !CanUseHand(vrPlayer.RightHandInteractor, trigger)))
            return false;

        var headset = head.position;
        if (!LadderGeometry.TryGetDescentMount(controller, box, trigger, headset,
                StartOfRound.Instance.collidersAndRoomMaskAndDefault, out mount, out var rung))
            return false;

        var mountedHead = headset + mount - PlayerController.transform.position;
        var targetDirection = Vector3.ProjectOnPlane(rung - mountedHead, Vector3.up);
        if (targetDirection.sqrMagnitude < 0.001f)
            targetDirection = Vector3.ProjectOnPlane(rung - mount, Vector3.up);

        var headDirection = Vector3.ProjectOnPlane(head.forward, Vector3.up);
        if (headDirection.sqrMagnitude < 0.001f)
            headDirection = Vector3.Cross(head.right, Vector3.up);
        yaw = Vector3.SignedAngle(headDirection, targetDirection, Vector3.up);
        return true;
    }

    private bool CanStayOnLadder()
    {
        return CanUseHands() && ladder && PlayerController.currentTriggerInAnimationWith == ladder &&
               PlayerController.inSpecialInteractAnimation && IsUsable(ladder, grabVolume);
    }

    private static bool TryGetLadderCollider(InteractTrigger trigger, out BoxCollider box)
    {
        box = null;
        return trigger && trigger.isLadder && trigger.TryGetComponent(out box) &&
               SupportsPhysicalClimbing(trigger, box);
    }

    private static bool IsUsable(InteractTrigger trigger, BoxCollider box)
    {
        return box && box.enabled && trigger.isActiveAndEnabled && trigger.interactable &&
               SupportsPhysicalClimbing(trigger, box);
    }

    private static bool SupportsPhysicalClimbing(InteractTrigger trigger, BoxCollider box)
    {
        return trigger.isLadder && !trigger.touchTrigger && !trigger.triggerOnce && !trigger.RandomChanceTrigger &&
               trigger.topOfLadderPosition && trigger.bottomOfLadderPosition &&
               Vector3.Dot(box.transform.up, Vector3.up) > 0.5f;
    }

    private bool TryFindLadder(VRInteractor hand, Vector3 handPosition, out BoxCollider box,
        out InteractTrigger trigger, out Vector3 contact)
    {
        box = null;
        trigger = null;
        contact = default;
        var bestDistance = float.PositiveInfinity;
        var count = UnityEngine.Physics.OverlapSphereNonAlloc(handPosition, GRAB_RADIUS, colliderPool,
            INTERACT_TRIGGER_MASK, QueryTriggerInteraction.Collide);
        for (var i = 0; i < count; i++)
        {
            if (colliderPool[i] is not BoxCollider candidate ||
                !candidate.TryGetComponent<InteractTrigger>(out var candidateTrigger) ||
                !IsUsable(candidateTrigger, candidate) || candidateTrigger.usingLadder ||
                candidateTrigger.isPlayingSpecialAnimation ||
                (candidateTrigger.interactCooldown && candidateTrigger.currentCooldownValue >= 0f) ||
                !CanUseHand(hand, candidateTrigger) || !TryGetContact(candidate, handPosition, out var point))
                continue;

            var distance = (point - handPosition).sqrMagnitude;
            if (distance >= bestDistance)
                continue;

            box = candidate;
            trigger = candidateTrigger;
            contact = point;
            bestDistance = distance;
        }

        return box != null;
    }

    private bool TryGetContact(BoxCollider box, Vector3 handPosition, out Vector3 contact)
    {
        contact = box.ClosestPoint(handPosition);
        var bodyReach = Vector3.ProjectOnPlane(contact - PlayerController.transform.position, Vector3.up);
        if ((contact - handPosition).sqrMagnitude > GRAB_RADIUS * GRAB_RADIUS ||
            bodyReach.sqrMagnitude > MAX_BODY_REACH * MAX_BODY_REACH)
            return false;

        return LadderGeometry.CanReach(head.position, contact, StartOfRound.Instance.collidersAndRoomMaskAndDefault);
    }

    private static bool TryGetHandPose(VRInteractor hand, out Vector3 position, out Quaternion rotation)
    {
        var actions = Actions.Instance;
        var tracking = hand.IsRightHand ? actions.RightHandTrackingState : actions.LeftHandTrackingState;
        position = (hand.IsRightHand ? actions.RightHandPosition : actions.LeftHandPosition).ReadValue<Vector3>();
        rotation = (hand.IsRightHand ? actions.RightHandRotation : actions.LeftHandRotation).ReadValue<Quaternion>();
        const InputTrackingState pose = InputTrackingState.Position | InputTrackingState.Rotation;
        return ((InputTrackingState)tracking.ReadValue<int>() & pose) == pose &&
               float.IsFinite(position.sqrMagnitude) && Quaternion.Dot(rotation, rotation) is > 0.5f and < 1.5f;
    }

    private bool UpdateGrip(ref Grip grip, out Vector3 position)
    {
        position = default;
        if (grip == null)
            return false;

        if (!grip.Anchor || !CanUseHand(grip.Hand, ladder) ||
            (grip.Anchor.position - head.position).sqrMagnitude > MAX_HOLD_REACH * MAX_HOLD_REACH ||
            !TryGetHandPose(grip.Hand, out position, out var rotation))
        {
            Release(ref grip);
            return false;
        }

        var action = grip.Hand.InteractAction;
        if (action?.IsPressed() == true)
        {
            grip.Anchor.rotation = origin.rotation * rotation * grip.Hand.TrackedController.localRotation;
            return false;
        }

        var released = action is { enabled: true } && action.WasReleasedThisFrame();
        Release(ref grip);
        return released;
    }

    private void Release(ref Grip grip)
    {
        if (grip == null)
            return;

        if (grip.Hand && VRSession.Instance && VRSession.Instance.LocalPlayer == vrPlayer)
        {
            grip.Hand.SnapTo(null);
            grip.Hand.FingerCurler.ForceFist(false);
        }

        if (grip.Anchor)
            Object.Destroy(grip.Anchor.gameObject);
        grip = null;
    }

    private sealed class Grip(VRInteractor hand, Transform anchor)
    {
        internal VRInteractor Hand { get; } = hand;
        internal Transform Anchor { get; } = anchor;
    }
}

[LCVRPatch]
[HarmonyPatch]
internal static class LadderClimbingPatches
{
    [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.Update))]
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> ApplyFlingSpeed(IEnumerable<CodeInstruction> instructions)
    {
        var matcher = new CodeMatcher(instructions)
            .MatchForward(false, new CodeMatch(OpCodes.Ldc_R4, -150f),
                new CodeMatch(OpCodes.Ldarg_0),
                new CodeMatch(OpCodes.Ldfld, AccessTools.Field(typeof(PlayerControllerB), nameof(PlayerControllerB.jumpForce))),
                new CodeMatch(OpCodes.Call, AccessTools.Method(typeof(Mathf), nameof(Mathf.Clamp),
                    [typeof(float), typeof(float), typeof(float)])),
                new CodeMatch(OpCodes.Stfld, AccessTools.Field(typeof(PlayerControllerB), nameof(PlayerControllerB.fallValue))));

        if (matcher.IsValid)
            matcher.Advance(2).Set(OpCodes.Call, ((Func<PlayerControllerB, float>)GetMaxUpwardSpeed).Method);
        else
            Logger.LogWarning("Could not find the gravity clamp for ladder flings.");

        return matcher.InstructionEnumeration();
    }

    private static float GetMaxUpwardSpeed(PlayerControllerB player)
    {
        var localPlayer = VRSession.Instance?.LocalPlayer;
        return localPlayer && localPlayer.PlayerController == player && localPlayer.LadderClimbing?.IsFlinging == true
            ? Mathf.Max(player.jumpForce, LadderClimbing.MAX_FLING_SPEED)
            : player.jumpForce;
    }

    [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.CancelSpecialTriggerAnimations))]
    [HarmonyPrefix]
    private static void OnCancelSpecialTriggerAnimations(PlayerControllerB __instance)
    {
        var player = VRSession.Instance?.LocalPlayer;
        if (player && player.PlayerController == __instance)
            player.LadderClimbing.Stop();
    }

    [HarmonyPatch(typeof(InteractTrigger), nameof(InteractTrigger.CancelLadderAnimation))]
    [HarmonyPrefix]
    private static bool OnCancelLadderAnimation(InteractTrigger __instance)
    {
        var player = VRSession.Instance?.LocalPlayer;
        if (!player || !player.LadderClimbing.IsUsingLadder(__instance))
            return true;

        player.LadderClimbing.Stop();
        return false;
    }
}
