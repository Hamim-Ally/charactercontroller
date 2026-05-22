using Godot;
using System;

public partial class Player : CharacterBody3D
{
	public enum MovementState { Idle, Walk, Run, Air }
	public enum CombatStance   { Locomotion, CombatLock }

	// -------------------------------------------------------------------------
	// SYSTEM SPINE / NODE REGISTER (HARDCODED BACKING FIELDS)
	// -------------------------------------------------------------------------
	private Node3D CameraTarget; 
	private Node3D YawPivot;     
	private Node3D PitchPivot;   
	private Node3D EffectsPivot; 
	private Camera3D GameCamera; 
	private Node3D Visuals;      

	[ExportGroup("Locomotion Mechanics")]
	[Export] public float WalkingSpeed { get; set; } = 3.0f;
	[Export] public float RunningSpeed { get; set; } = 5.0f;
	[Export] public float JumpVelocity { get; set; } = 4.5f;
	[Export] public float GroundAccel { get; set; } = 10.0f;
	[Export] public float AirAccel { get; set; } = 2.5f;

	[ExportGroup("Camera Rig Interpolation")]
	[Export] public float TargetFollowSpeed { get; set; } = 18.0f; 
	[Export] public float EffectsSmoothSpeed { get; set; } = 14.0f; 
	[Export] public Vector3 CameraOffset { get; set; } = new Vector3(0, 1.5f, 0);

	[ExportGroup("Telemetry Head Bob")]
	[Export] public float BobBaseFrequency { get; set; } = 3.5f; 
	[Export] public float BobBaseAmplitude { get; set; } = 0.015f; 

	[ExportGroup("User Input Config")]
	[Export] public float MouseSensitivity { get; set; } = 0.002f;
	[Export] public float ControllerSensitivity { get; set; } = 2.5f;
	[Export] public float MinPitchRad { get; set; } = Mathf.DegToRad(-45.0f);
	[Export] public float MaxPitchRad { get; set; } = Mathf.DegToRad(80.0f);

	[ExportGroup("Camera FOV Configuration")]
	[Export] public float BaseFov { get; set; } = 75.0f;
	[Export] public float SprintFov { get; set; } = 85.0f;
	[Export] public float FovChangeSpeed { get; set; } = 8.0f;

	// -------------------------------------------------------------------------
	// THE ARCHITECTURAL CORE STATE BACKBONE
	// -------------------------------------------------------------------------
	private MovementState _currentState = MovementState.Idle;
	private CombatStance _currentStance = CombatStance.Locomotion;

	private float _trackedPitch = 0.0f;
	private Vector3 _smoothedTargetPos;
	private Vector3 _proceduralBobPos;
	private float _bobTime = 0.0f;
	private const float DEADZONE = 0.2f;

	private float _stateTransitionBuffer = 0.0f;
	private const float STATE_DEBOUNCE_DELAY = 0.15f;

	public override void _Ready()
	{
		Input.MouseMode = Input.MouseModeEnum.Captured;

		// ---------------------------------------------------------------------
		// FIXED HARDCODED PATH MATRIX (Reflects strict nested hierarchy)
		// ---------------------------------------------------------------------
		CameraTarget = GetNodeOrNull<Node3D>("CameraTarget");
		YawPivot     = GetNodeOrNull<Node3D>("CameraTarget/YawPivot");
		PitchPivot   = GetNodeOrNull<Node3D>("CameraTarget/YawPivot/PitchPivot");
		EffectsPivot = GetNodeOrNull<Node3D>("CameraTarget/YawPivot/PitchPivot/EffectsPivot");
		GameCamera   = GetNodeOrNull<Camera3D>("CameraTarget/YawPivot/PitchPivot/EffectsPivot/SpringArm3D/Camera3D");
		Visuals      = GetNodeOrNull<Node3D>("Visuals");

		// Hard Stop Safety Net: If any path fails, freeze processing to prevent NullReference exceptions
		if (CameraTarget == null || YawPivot == null || PitchPivot == null || EffectsPivot == null || GameCamera == null || Visuals == null)
		{
			GD.PrintErr("CRITICAL HARDCODE FAILURE: One or more scene tree node paths are missing or misspelled!");
			SetProcess(false);
			SetPhysicsProcess(false);
			return;
		}

		GameCamera.Fov = BaseFov;

		// Bootstrap tracking engine positions cleanly
		_smoothedTargetPos = GlobalPosition + CameraOffset;
		CameraTarget.GlobalPosition = _smoothedTargetPos;
	}

	public override void _Input(InputEvent @event)
	{
		if (@event is InputEventMouseMotion mouseMotion)
		{
			// Direct Manipulation of Single Responsibility Rotation Nodes
			YawPivot.RotateY(-mouseMotion.Relative.X * MouseSensitivity);
			
			_trackedPitch -= mouseMotion.Relative.Y * MouseSensitivity;
			EnforceAndApplyPitch();
		}
	}

	public override void _PhysicsProcess(double delta)
	{
		HandleControllerLook(delta);

		Vector3 currentVelocity = Velocity;
		bool isGrounded = IsOnFloor();
		Vector2 rawInputVector = Input.GetVector("Left", "Right", "Forward", "Backward");
		bool hasIntent = rawInputVector.Length() > DEADZONE;
		bool isSprinting = Input.IsActionPressed("Sprint");

		// 1. EVALUATE SYSTEM STATES
		EvaluateSystemArchitectureStates(delta, isGrounded, hasIntent, isSprinting, currentVelocity);

		float currentTargetSpeed = (_currentState == MovementState.Run) ? RunningSpeed : WalkingSpeed;
		float accelerationCoefficient = isGrounded ? GroundAccel : AirAccel;

		if (!isGrounded)
			currentVelocity += GetGravity() * (float)delta;

		if (Input.IsActionJustPressed("Jump") && isGrounded)
			currentVelocity.Y = JumpVelocity;

		// 2. READ MOVEMENT DIRECTION FROM THE SINGLE SYSTEM AUTHORITY (YawPivot)
		Basis authoritativeHeadingBasis = new Basis(Vector3.Up, YawPivot.GlobalRotation.Y);
		Vector3 movementIntentDirection = authoritativeHeadingBasis * new Vector3(rawInputVector.X, 0, rawInputVector.Y);

		if (hasIntent)
		{
			movementIntentDirection = movementIntentDirection.Normalized();
			currentVelocity.X = Mathf.MoveToward(currentVelocity.X, movementIntentDirection.X * currentTargetSpeed, accelerationCoefficient * (float)delta);
			currentVelocity.Z = Mathf.MoveToward(currentVelocity.Z, movementIntentDirection.Z * currentTargetSpeed, accelerationCoefficient * (float)delta);
		}
		else
		{
			currentVelocity.X = Mathf.MoveToward(currentVelocity.X, 0, accelerationCoefficient * (float)delta);
			currentVelocity.Z = Mathf.MoveToward(currentVelocity.Z, 0, accelerationCoefficient * (float)delta);
		}

		Velocity = currentVelocity;
		MoveAndSlide();

		// 3. PRESENTATION STEP: Handle Visual Mesh Facing Adjustments
		float airFactor = (_currentState == MovementState.Air) ? 0.3f : 1.0f;
		ProcessVisualRepresentationRotation(movementIntentDirection, delta, airFactor);

		// ---------------------------------------------------------------------
		// THE PIPELINE EXECUTION MATRICES (ZERO ACCUMULATED INPUT DELAY)
		// ---------------------------------------------------------------------
		
		// TRANSFORM LAYER 1: Spatial Camera Target Tracking (Position Only)
		Vector3 targetDestination = GlobalPosition + CameraOffset;
		float rigWeight = 1.0f - Mathf.Exp(-TargetFollowSpeed * (float)delta);
		_smoothedTargetPos = _smoothedTargetPos.Lerp(targetDestination, rigWeight);
		CameraTarget.GlobalPosition = _smoothedTargetPos;

		// TRANSFORM LAYER 2: Pure Telemetry-Driven Head Bob (Calculated via Physical Vector Velocity)
		Vector3 rawCalculatedBob = CalculateTelemetryHeadBob(delta, isGrounded, Velocity);
		float proceduralWeight = 1.0f - Mathf.Exp(-EffectsSmoothSpeed * (float)delta);
		_proceduralBobPos = _proceduralBobPos.Lerp(rawCalculatedBob, proceduralWeight);
		EffectsPivot.Position = _proceduralBobPos; 

		// RENDER PIXEL STEP: Field-of-view updates scale completely independently
		float targetFov = (_currentState == MovementState.Run) ? SprintFov : BaseFov;
		float fovWeight = 1.0f - Mathf.Exp(-FovChangeSpeed * (float)delta);
		GameCamera.Fov = Mathf.Lerp(GameCamera.Fov, targetFov, fovWeight);
	}

	private void EvaluateSystemArchitectureStates(double delta, bool isGrounded, bool hasIntent, bool isSprinting, Vector3 velocity)
	{
		float speedMagnitude = new Vector3(velocity.X, 0, velocity.Z).Length();

		if (!isGrounded)
		{
			_currentState = MovementState.Air;
			_stateTransitionBuffer = 0.0f;
			return;
		}

		MovementState calculatedTargetState;
		if (speedMagnitude < 0.2f || !hasIntent)
		{
			calculatedTargetState = MovementState.Idle;
		}
		else
		{
			calculatedTargetState = (isSprinting && speedMagnitude > WalkingSpeed * 0.8f) 
				? MovementState.Run 
				: MovementState.Walk;
		}

		if (calculatedTargetState == _currentState)
		{
			_stateTransitionBuffer = 0.0f;
		}
		else
		{
			_stateTransitionBuffer += (float)delta;
			if (_stateTransitionBuffer >= STATE_DEBOUNCE_DELAY)
			{
				_currentState = calculatedTargetState;
				_stateTransitionBuffer = 0.0f;
			}
		}
	}

	private void ProcessVisualRepresentationRotation(Vector3 moveIntent, double delta, float airFactor)
	{
		float targetHeadingAngle;

		if (_currentStance == CombatStance.Locomotion)
		{
			if (moveIntent.Length() < 0.05f) return;
			targetHeadingAngle = Mathf.Atan2(-moveIntent.X, -moveIntent.Z);
		}
		else
		{
			targetHeadingAngle = YawPivot.GlobalRotation.Y;
		}

		float blendWeight = 1.0f - Mathf.Exp(-12.0f * airFactor * (float)delta);
		float interpolatedYaw = Mathf.LerpAngle(Visuals.Rotation.Y, targetHeadingAngle, blendWeight);
		Visuals.Rotation = new Vector3(Visuals.Rotation.X, interpolatedYaw, Visuals.Rotation.Z);
	}

	private void HandleControllerLook(double delta)
	{
		Vector2 lookDir = Input.GetVector("LookLeft", "LookRight", "LookUp", "LookDown");

		if (lookDir.Length() > DEADZONE)
		{
			YawPivot.RotateY(-lookDir.X * ControllerSensitivity * (float)delta);
			_trackedPitch -= lookDir.Y * ControllerSensitivity * (float)delta;
			EnforceAndApplyPitch();
		}
	}

	private void EnforceAndApplyPitch()
	{
		_trackedPitch = Mathf.Clamp(_trackedPitch, MinPitchRad, MaxPitchRad);
		PitchPivot.Rotation = new Vector3(_trackedPitch, 0, 0);
	}

	private Vector3 CalculateTelemetryHeadBob(double delta, bool isGrounded, Vector3 velocity)
	{
		Vector3 localBobVector = Vector3.Zero;
		Vector3 horizontalVelocity = new Vector3(velocity.X, 0, velocity.Z);
		float currentSpeed = horizontalVelocity.Length();

		if (isGrounded && currentSpeed > 0.1f)
		{
			float dynamicFrequency = BobBaseFrequency * (currentSpeed / WalkingSpeed);
			float dynamicAmplitude = BobBaseAmplitude * (currentSpeed / WalkingSpeed);

			_bobTime += (float)delta * dynamicFrequency;
			localBobVector.Y = Mathf.Abs(Mathf.Sin(_bobTime)) * dynamicAmplitude;
			localBobVector.X = Mathf.Cos(_bobTime / 2.0f) * (dynamicAmplitude * 0.5f);
		}
		else
		{
			_bobTime = Mathf.MoveToward(_bobTime, 0.0f, (float)delta * 5.0f);
		}

		return localBobVector;
	}
}
