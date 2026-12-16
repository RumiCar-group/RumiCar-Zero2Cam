namespace RumiCar.Protocol;

/// <summary>Capability names carried in pack manifests (docs 4.1), shown in Japanese.</summary>
public static class Capability
{
    public static string Describe(IEnumerable<string> names) => string.Join(" / ", names.Select(Describe));

    public static string Describe(string name) => name switch
    {
        "walls" => "壁",
        "traffic_light" => "信号機",
        "vehicle" => "車両",
        "intersection" => "交差点",
        _ => name,
    };

    /// <summary>Detector names of the cam_drive logic, shown in Japanese.</summary>
    public static string DescribeDetector(string name) => name switch
    {
        "traffic_light_red" => "赤信号",
        "traffic_light_green" => "青信号",
        "vehicle" => "車両",
        "intersection" => "交差点",
        "intersection_left" => "交差点(左)",
        "intersection_right" => "交差点(右)",
        "" => "?",
        _ => name,
    };

    /// <summary>State names of the shipped logics (tof_drive, cam_drive), shown in Japanese next to the name.</summary>
    public static string DescribeState(string name) => name switch
    {
        "CRUISE" => "巡航",
        "TURN_LEFT" => "左旋回",
        "TURN_RIGHT" => "右旋回",
        "EMERGENCY_BRAKE" => "非常ブレーキ",
        "RECOVER_REVERSE" => "後退による回復",
        "SENSOR_FAULT" => "センサー異常",
        "SIGNAL_APPROACH" => "赤信号に接近",
        "SIGNAL_STOP" => "赤信号で停止",
        "SIGNAL_RESUME" => "赤信号からの発進",
        "FOLLOW" => "前方車両に追従",
        "FOLLOW_WAIT" => "駐車車両の後方で待機",
        "OVERTAKE_OUT" => "追い越し：進路変更",
        "OVERTAKE_PASS" => "追い越し：並走",
        "OVERTAKE_IN" => "追い越し：車線へ復帰",
        "INTERSECTION_APPROACH" => "交差点に接近",
        "INTERSECTION_STOP" => "交差点で停止",
        "INTERSECTION_CROSS" => "交差点を直進",
        "INTERSECTION_TURN" => "交差点で右左折",
        _ => "",
    };
}
