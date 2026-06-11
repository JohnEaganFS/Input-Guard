namespace InputGuard
{
    internal static class InputGuardConstants
    {
        public const string LogPrefix = "[Input Guard]";

        public const byte ProtocolVersion = 1;
        public const byte FeatureMovement = 1 << 0;
        public const byte FeatureBladeAngle = 1 << 1;
        public const byte FeatureFlags = FeatureMovement | FeatureBladeAngle;

        public const string HelloMessageName = "InputGuard.Hello";
        public const string MoveHeartbeatMessageName = "InputGuard.MoveHeartbeat";
        public const string BladeInputMessageName = "InputGuard.BladeInput";
        public const string BladeRelayMessageName = "InputGuard.BladeRelay";

        public const bool EnableServerStaleMoveInputPolicy = true;
        public const bool EnableUnreliableBladeAngleInput = true;

        public const float MoveInputHeartbeatIntervalSeconds = 0.075f;
        public const float MoveInputHardNeutralSeconds = 0.35f;
        public const float MoveInputNeutralThreshold = 0.05f;

        public const float HelloRetryIntervalSeconds = 1f;
    }
}
