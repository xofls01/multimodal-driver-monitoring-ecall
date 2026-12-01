using UnityEngine;

/// <summary>
/// 시뮬레이터 화면을 초당 30장으로 제한한다. 제한이 없으면 Unity 가 CPU 한 코어를 다 써서,
/// 같은 PC 에서 도는 실시간 운전자 모델(카메라 분석)이 느려진다. 씬에 추가할 필요 없이 자동 적용.
/// </summary>
public static class FrameRateCap
{
    public const int TargetFps = 30;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Apply()
    {
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = TargetFps;
    }
}
