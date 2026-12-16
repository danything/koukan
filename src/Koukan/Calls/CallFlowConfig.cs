namespace Koukan.Calls;

/// <summary>着信の流れの設定</summary>
/// <param name="RingTimeout">内線を鳴らして留守電に回すまで</param>
/// <param name="SpoolDir">留守電 (voicemail/) と FAX (fax/、送るものは fax/out/) のフォルダ</param>
/// <param name="Greeting">留守電の案内。8 kHz の μ-law の生のファイル</param>
public sealed record CallFlowConfig(TimeSpan RingTimeout, string SpoolDir, string Greeting, int VoicemailMaxSeconds);
