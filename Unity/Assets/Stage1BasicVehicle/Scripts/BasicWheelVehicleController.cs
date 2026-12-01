using UnityEngine;

#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

[RequireComponent(typeof(Rigidbody))]
public class BasicWheelVehicleController : MonoBehaviour
{
    public enum VehicleControlMode
    {
        Manual,
        Remote
    }

    [Header("Wheel Colliders")]
    public WheelCollider frontLeftCollider;
    public WheelCollider frontRightCollider;
    public WheelCollider rearLeftCollider;
    public WheelCollider rearRightCollider;

    [Header("Wheel Visual Pivots")]
    public Transform frontLeftVisual;
    public Transform frontRightVisual;
    public Transform rearLeftVisual;
    public Transform rearRightVisual;

    [Header("Vehicle Settings")]
    public float maxMotorTorque = 1800f;
    public float reverseMotorTorque = 900f;
    public float maxBrakeTorque = 3500f;
    public float handbrakeTorque = 5500f;
    public float maxSteeringAngle = 30f;
    public float maxSpeedKph = 120f;
    public float steeringResponse = 3.5f;
    public float rollingResistanceTorque = 25f;

    [Header("Control Mode")]
    public VehicleControlMode controlMode = VehicleControlMode.Manual;
    public CruiseControlController cruiseController;
    public CautionLaneAssistController cautionLaneAssist;
    public float remoteCommandTimeoutSeconds = 0.75f;
    [Range(0f, 1f)] public float connectionLostBrakeInput = 0.3f;

    [Header("Driver Keys During Cruise")]
    // 크루즈(기본 60 km/h) 중 키보드: W 가속, S 감속, Space 브레이크, Shift+W 급가속, A/D 조향.
    // 키를 놓으면 크루즈가 목표 속도로 되돌립니다. 주의(Caution) 동안은 급가속·차선 이탈을 막습니다.
    public bool driverKeysDuringCruise = true;
    [Range(0f, 1f)] public float driverAccelerateThrottle = 0.45f;
    [Range(0f, 1f)] public float driverBoostThrottle = 1f;
    public float driverBoostTorqueMultiplier = 1.8f;
    [Range(0f, 1f)] public float driverDecelerateBrake = 0.2f;
    [Range(0f, 1f)] public float driverSpaceBrake = 1f;
    // 주행 중 A/D 는 차선 변경 정도로만 꺾이게 작게 (1 이면 정지 상태처럼 최대로 꺾여 도로를 벗어남)
    [Range(0.02f, 1f)] public float driverCruiseSteeringScale = 0.07f;

    public float CurrentSpeedKph { get; private set; }
    public float CurrentSteeringInput { get; private set; }
    public float CurrentThrottleInput { get; private set; }
    public float CurrentBrakeInput { get; private set; }
    public bool RemoteHazard { get; private set; }
    public bool RemoteEcall { get; private set; }
    public bool EmergencyOverrideActive { get; private set; }
    // 비상 정차 도중 운전자가 직접 조작해 주도권을 가져간 상태. 이 동안 TCP 의 cruise/remote 명령이
    // 운전자 조작을 다시 막지 않도록 수동 모드를 유지합니다. R 리셋, M/C 키, 새 Danger 로 끝납니다.
    public bool DriverTakeoverActive { get; private set; }
    // 주의 상태라서 운전자의 가속(W, Shift+W) 요청을 크루즈 속도로 제한하고 있는 중
    public bool DriverAccelLimited { get; private set; }
    // 주의 상태라서 운전자 조향(A/D)에 차선 유지 보정을 거는 중(실제 개입 여부는 cautionLaneAssist.IsActive)
    public bool DriverLaneAssistAuthorized { get; private set; }
    // 운전자 키보드 입력의 크기(0~1). 비상 제어 중에도 읽기는 계속하므로 개입 여부 판단에 씁니다.
    public float DriverInputMagnitude
    {
        get
        {
            return Mathf.Max(
                Mathf.Abs(steeringInput),
                Mathf.Abs(throttleInput),
                handbrakeInput ? 1f : 0f
            );
        }
    }
    public string EffectiveControlMode
    {
        get
        {
            if (EmergencyOverrideActive)
            {
                return "Emergency";
            }
            if (DriverTakeoverActive)
            {
                return "DriverTakeover";
            }
            if (controlMode == VehicleControlMode.Remote)
            {
                return "Remote";
            }
            if (cruiseController != null && cruiseController.cruiseEnabled)
            {
                return "Cruise";
            }
            return "Manual";
        }
    }
    public bool IsRemoteCommandFresh
    {
        get
        {
            return lastRemoteCommandTime >= 0f
                && Time.realtimeSinceStartup - lastRemoteCommandTime
                    <= remoteCommandTimeoutSeconds;
        }
    }

    private Rigidbody vehicleBody;
    private float throttleInput;
    private float steeringInput;
    private bool handbrakeInput;
    private bool boostInput;
    private float remoteThrottleInput;
    private float remoteBrakeInput;
    private float remoteSteeringInput;
    private float emergencyThrottleInput;
    private float emergencyBrakeInput;
    private float emergencySteeringInput;
    private float lastRemoteCommandTime = -1f;
    private Vector3 initialPosition;
    private Quaternion initialRotation;

    private void Awake()
    {
        vehicleBody = GetComponent<Rigidbody>();
        if (cruiseController == null)
        {
            cruiseController = GetComponent<CruiseControlController>();
        }
        initialPosition = transform.position;
        initialRotation = transform.rotation;

        // 무게중심을 낮춰 급조향 시 전복 가능성을 줄입니다.
        vehicleBody.centerOfMass = new Vector3(0f, -0.25f, 0f);
    }

    private void Update()
    {
        ReadKeyboardInput();

        if (ResetKeyPressed())
        {
            ResetVehicle();
        }

        if (ModeToggleKeyPressed())
        {
            EndDriverTakeover();
            controlMode = controlMode == VehicleControlMode.Manual
                ? VehicleControlMode.Remote
                : VehicleControlMode.Manual;
        }

        if (CruiseToggleKeyPressed() && cruiseController != null)
        {
            EndDriverTakeover();
            cruiseController.SetEnabled(!cruiseController.cruiseEnabled);
        }
    }

    private void FixedUpdate()
    {
#if UNITY_6000_0_OR_NEWER
        Vector3 currentVelocity = vehicleBody.linearVelocity;
#else
        Vector3 currentVelocity = vehicleBody.velocity;
#endif
        CurrentSpeedKph = currentVelocity.magnitude * 3.6f;
        float signedForwardSpeedKph =
            Vector3.Dot(transform.forward, currentVelocity) * 3.6f;

        bool useEmergencyControl = EmergencyOverrideActive;
        bool useRemoteControl = controlMode == VehicleControlMode.Remote;
        bool useCruiseControl = !useEmergencyControl
            && !useRemoteControl
            && cruiseController != null
            && cruiseController.cruiseEnabled;
        bool remoteCommandFresh = IsRemoteCommandFresh;
        bool driverKeysInCruise = useCruiseControl && driverKeysDuringCruise;
        // 주의(Caution)일 때만 운전자 키 조작을 제한한다. 정상일 때는 막지 않는다. Danger 는 비상 제어가 맡는다.
        bool driverRestricted = driverKeysInCruise && DriverStateIs("Caution");
        float requestedSteering = useEmergencyControl
            ? emergencySteeringInput
            : useRemoteControl && remoteCommandFresh
                ? remoteSteeringInput
                : useRemoteControl ? 0f
                : useCruiseControl ? (driverKeysInCruise ? steeringInput * driverCruiseSteeringScale : 0f)
                : steeringInput;
        DriverLaneAssistAuthorized = driverRestricted;

        if (cautionLaneAssist != null)
        {
            UnityTcpVehicleBridge bridge = cautionLaneAssist.bridge;
            bool laneAssistAuthorized = (!useEmergencyControl && useRemoteControl
                && remoteCommandFresh && bridge != null
                && bridge.CurrentDriverState == "Caution"
                && bridge.LatestCommand != null && bridge.LatestCommand.can_active)
                || driverRestricted;
            // For the two intermittent-warning demos, complete an already
            // started recovery before handing the wheel back. Normal alone
            // never starts an intervention; Danger still owns all controls.
            bool completeRecovery = !useEmergencyControl && cautionLaneAssist.CanCompleteRecovery
                && bridge != null && bridge.IsConnected && bridge.LatestCommand != null
                && (bridge.CurrentDriverState == "Normal" || bridge.CurrentDriverState == "Caution")
                && ((useRemoteControl && remoteCommandFresh && bridge.LatestCommand.can_active)
                    || (useCruiseControl && !bridge.LatestCommand.can_active));
            requestedSteering = cautionLaneAssist.FilterSteering(
                requestedSteering, CurrentSpeedKph, Time.fixedDeltaTime, laneAssistAuthorized || completeRecovery);
        }

        CurrentSteeringInput = Mathf.MoveTowards(
            CurrentSteeringInput,
            requestedSteering,
            steeringResponse * Time.fixedDeltaTime
        );

        float speedRatio = Mathf.InverseLerp(0f, maxSpeedKph, CurrentSpeedKph);
        float steeringLimitFactor = Mathf.Lerp(1f, 0.45f, speedRatio);
        float steeringAngle =
            CurrentSteeringInput * maxSteeringAngle * steeringLimitFactor;

        frontLeftCollider.steerAngle = steeringAngle;
        frontRightCollider.steerAngle = steeringAngle;

        float motorTorque = 0f;
        float brakeTorque = 0f;
        bool accelLimited = false;

        if (useEmergencyControl)
        {
            if (signedForwardSpeedKph < maxSpeedKph)
            {
                motorTorque = emergencyThrottleInput * maxMotorTorque;
            }
            brakeTorque = emergencyBrakeInput * maxBrakeTorque;
        }
        else if (useRemoteControl)
        {
            if (remoteCommandFresh)
            {
                if (signedForwardSpeedKph < maxSpeedKph)
                {
                    motorTorque = remoteThrottleInput * maxMotorTorque;
                }
                brakeTorque = remoteBrakeInput * maxBrakeTorque;
            }
            else
            {
                // 원격 명령이 끊기면 가속을 해제하고 완만하게 제동합니다.
                motorTorque = 0f;
                brakeTorque = connectionLostBrakeInput * maxBrakeTorque;
            }
        }
        else if (driverKeysInCruise && handbrakeInput)
        {
            // Space: 브레이크 (주의 중에도 감속은 항상 허용)
            brakeTorque = driverSpaceBrake * maxBrakeTorque;
        }
        else if (driverKeysInCruise && throttleInput < 0f)
        {
            // S: 감속. 놓으면 크루즈가 목표 속도로 다시 올린다.
            brakeTorque = driverDecelerateBrake * maxBrakeTorque;
        }
        else if (driverKeysInCruise && throttleInput > 0f && !driverRestricted)
        {
            // W: 가속, Shift+W: 급가속. 놓으면 크루즈가 목표 속도로 다시 줄인다.
            if (signedForwardSpeedKph < maxSpeedKph)
            {
                motorTorque = boostInput
                    ? driverBoostThrottle * maxMotorTorque * driverBoostTorqueMultiplier
                    : driverAccelerateThrottle * maxMotorTorque;
            }
        }
        else if (useCruiseControl)
        {
            // 주의 중 W/Shift+W 는 무시하고 크루즈 속도를 유지한다(가속 제한).
            accelLimited = driverRestricted && throttleInput > 0f;
            cruiseController.CalculateControl(
                CurrentSpeedKph,
                out float cruiseThrottle,
                out float cruiseBrake
            );
            if (signedForwardSpeedKph < maxSpeedKph)
            {
                motorTorque = cruiseThrottle * maxMotorTorque;
            }
            brakeTorque = cruiseBrake * maxBrakeTorque;
        }
        else if (handbrakeInput)
        {
            brakeTorque = handbrakeTorque;
        }
        else if (throttleInput > 0f)
        {
            if (signedForwardSpeedKph < maxSpeedKph)
            {
                motorTorque = throttleInput * maxMotorTorque;
            }
        }
        else if (throttleInput < 0f)
        {
            // 전진 중 S를 누르면 브레이크, 거의 멈춘 뒤에는 후진합니다.
            if (signedForwardSpeedKph > 2f)
            {
                brakeTorque = -throttleInput * maxBrakeTorque;
            }
            else if (signedForwardSpeedKph > -25f)
            {
                motorTorque = throttleInput * reverseMotorTorque;
            }
        }
        else
        {
            brakeTorque = rollingResistanceTorque;
        }

        DriverAccelLimited = accelLimited;
        CurrentThrottleInput = Mathf.Clamp01(
            motorTorque == 0f ? 0f : Mathf.Abs(motorTorque) / maxMotorTorque
        );
        CurrentBrakeInput = Mathf.Clamp01(brakeTorque / maxBrakeTorque);

        // 기본 데모는 후륜 구동으로 구성합니다.
        rearLeftCollider.motorTorque = motorTorque;
        rearRightCollider.motorTorque = motorTorque;

        ApplyBrakeTorque(brakeTorque);
    }

    private void LateUpdate()
    {
        UpdateWheelVisual(frontLeftCollider, frontLeftVisual);
        UpdateWheelVisual(frontRightCollider, frontRightVisual);
        UpdateWheelVisual(rearLeftCollider, rearLeftVisual);
        UpdateWheelVisual(rearRightCollider, rearRightVisual);
    }

    private void ApplyBrakeTorque(float torque)
    {
        frontLeftCollider.brakeTorque = torque;
        frontRightCollider.brakeTorque = torque;
        rearLeftCollider.brakeTorque = torque;
        rearRightCollider.brakeTorque = torque;
    }

    private static void UpdateWheelVisual(
        WheelCollider wheelCollider,
        Transform visualPivot
    )
    {
        if (wheelCollider == null || visualPivot == null)
        {
            return;
        }

        wheelCollider.GetWorldPose(out Vector3 position, out Quaternion rotation);
        visualPivot.SetPositionAndRotation(position, rotation);
    }

    private void ReadKeyboardInput()
    {
#if ENABLE_INPUT_SYSTEM
        Keyboard keyboard = Keyboard.current;
        if (keyboard == null)
        {
            throttleInput = 0f;
            steeringInput = 0f;
            handbrakeInput = false;
            return;
        }

        bool forward = keyboard.wKey.isPressed || keyboard.upArrowKey.isPressed;
        bool backward = keyboard.sKey.isPressed || keyboard.downArrowKey.isPressed;
        bool left = keyboard.aKey.isPressed || keyboard.leftArrowKey.isPressed;
        bool right = keyboard.dKey.isPressed || keyboard.rightArrowKey.isPressed;

        throttleInput = (forward ? 1f : 0f) - (backward ? 1f : 0f);
        steeringInput = (right ? 1f : 0f) - (left ? 1f : 0f);
        handbrakeInput = keyboard.spaceKey.isPressed;
        boostInput = keyboard.leftShiftKey.isPressed || keyboard.rightShiftKey.isPressed;
#else
        bool forward = Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow);
        bool backward = Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow);
        bool left = Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow);
        bool right = Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow);

        throttleInput = (forward ? 1f : 0f) - (backward ? 1f : 0f);
        steeringInput = (right ? 1f : 0f) - (left ? 1f : 0f);
        handbrakeInput = Input.GetKey(KeyCode.Space);
        boostInput = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
#endif
    }

    private bool DriverStateIs(string state)
    {
        UnityTcpVehicleBridge bridge = cautionLaneAssist != null ? cautionLaneAssist.bridge : null;
        if (bridge == null)
        {
            bridge = GetComponent<UnityTcpVehicleBridge>();
        }
        return bridge != null && bridge.IsConnected && bridge.CurrentDriverState == state;
    }

    private static bool ResetKeyPressed()
    {
#if ENABLE_INPUT_SYSTEM
        return Keyboard.current != null && Keyboard.current.rKey.wasPressedThisFrame;
#else
        return Input.GetKeyDown(KeyCode.R);
#endif
    }

    private static bool ModeToggleKeyPressed()
    {
#if ENABLE_INPUT_SYSTEM
        return Keyboard.current != null && Keyboard.current.mKey.wasPressedThisFrame;
#else
        return Input.GetKeyDown(KeyCode.M);
#endif
    }

    private static bool CruiseToggleKeyPressed()
    {
#if ENABLE_INPUT_SYSTEM
        return Keyboard.current != null && Keyboard.current.cKey.wasPressedThisFrame;
#else
        return Input.GetKeyDown(KeyCode.C);
#endif
    }

    public void SetRemoteControl(
        float throttle,
        float brake,
        float steering,
        bool hazard,
        bool ecall,
        bool switchToRemoteMode = true
    )
    {
        remoteThrottleInput = Mathf.Clamp01(throttle);
        remoteBrakeInput = Mathf.Clamp01(brake);
        remoteSteeringInput = Mathf.Clamp(steering, -1f, 1f);
        if (!EmergencyOverrideActive)
        {
            RemoteHazard = hazard;
            RemoteEcall = ecall;
        }
        lastRemoteCommandTime = Time.realtimeSinceStartup;

        if (switchToRemoteMode)
        {
            controlMode = VehicleControlMode.Remote;
        }
    }

    public void SetManualMode()
    {
        controlMode = VehicleControlMode.Manual;
        remoteThrottleInput = 0f;
        remoteBrakeInput = 0f;
        remoteSteeringInput = 0f;
        if (!EmergencyOverrideActive)
        {
            RemoteHazard = false;
            RemoteEcall = false;
        }
    }

    public void SetAuxiliaryState(bool hazard, bool ecall)
    {
        if (EmergencyOverrideActive)
        {
            return;
        }

        RemoteHazard = hazard;
        RemoteEcall = ecall;
    }

    public void SetEmergencyControl(
        float throttle,
        float brake,
        float steering,
        bool hazard,
        bool ecall
    )
    {
        EmergencyOverrideActive = true;
        emergencyThrottleInput = Mathf.Clamp01(throttle);
        emergencyBrakeInput = Mathf.Clamp01(brake);
        emergencySteeringInput = Mathf.Clamp(steering, -1f, 1f);
        RemoteHazard = hazard;
        RemoteEcall = ecall;
    }

    public void ClearEmergencyControl()
    {
        EmergencyOverrideActive = false;
        emergencyThrottleInput = 0f;
        emergencyBrakeInput = 0f;
        emergencySteeringInput = 0f;
        RemoteHazard = false;
        RemoteEcall = false;
    }

    // 비상 정차 도중 운전자 개입: 비상 제어를 풀고 키보드(수동) 운전으로 넘깁니다.
    public void BeginDriverTakeover()
    {
        ClearEmergencyControl();
        SetManualMode();
        if (cruiseController != null)
        {
            cruiseController.SetEnabled(false);
        }
        DriverTakeoverActive = true;
    }

    public void EndDriverTakeover()
    {
        DriverTakeoverActive = false;
    }

    public void ResetVehicle()
    {
        EndDriverTakeover();
        EmergencyPullOverController emergencyController =
            GetComponent<EmergencyPullOverController>();
        if (emergencyController != null)
        {
            emergencyController.ResetEmergency();
        }

        transform.SetPositionAndRotation(initialPosition, initialRotation);
#if UNITY_6000_0_OR_NEWER
        vehicleBody.linearVelocity = Vector3.zero;
#else
        vehicleBody.velocity = Vector3.zero;
#endif
        vehicleBody.angularVelocity = Vector3.zero;
        CurrentSteeringInput = 0f;
        throttleInput = 0f;
        steeringInput = 0f;
        handbrakeInput = false;
    }
}
