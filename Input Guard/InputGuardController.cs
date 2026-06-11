using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace InputGuard
{
    internal sealed class InputGuardController : MonoBehaviour
    {
        public static InputGuardController Instance { get; private set; }

        private readonly HashSet<ulong> compatibleClientIds = new HashSet<ulong>();
        private readonly Dictionary<ulong, MoveFreshnessState> serverMoveStates = new Dictionary<ulong, MoveFreshnessState>();
        private readonly Dictionary<ulong, ClientMoveHeartbeatState> clientMoveHeartbeatStates = new Dictionary<ulong, ClientMoveHeartbeatState>();
        private readonly Dictionary<ulong, ushort> clientBladeSequences = new Dictionary<ulong, ushort>();
        private readonly Dictionary<ulong, SequenceState> serverBladeSequences = new Dictionary<ulong, SequenceState>();
        private readonly Dictionary<ulong, SequenceState> clientBladeRelaySequences = new Dictionary<ulong, SequenceState>();

        private NetworkManager registeredNetworkManager;
        private bool areMessageHandlersRegistered;
        private bool isSessionActive;
        private bool isServerCompatible;
        private float lastHelloSentTime = -999f;
        private int trustedVanillaBladeRelayDepth;

        public static void Create()
        {
            if (Instance != null)
            {
                return;
            }

            GameObject gameObject = new GameObject("InputGuardController");
            DontDestroyOnLoad(gameObject);
            Instance = gameObject.AddComponent<InputGuardController>();
        }

        public static void DestroyInstance()
        {
            if (Instance == null)
            {
                return;
            }

            InputGuardController instance = Instance;
            Instance = null;
            Destroy(instance.gameObject);
        }

        private void OnDestroy()
        {
            UnregisterMessageHandlers();
            ResetSessionState();
            if (Instance == this)
            {
                Instance = null;
            }
        }

        private void Update()
        {
            NetworkManager networkManager = NetworkManager.Singleton;
            if (networkManager != registeredNetworkManager)
            {
                SwitchNetworkManager(networkManager);
            }

            if (networkManager == null || !networkManager.IsListening)
            {
                ResetSessionState();
                return;
            }

            EnsureMessageHandlersRegistered(networkManager);
            BeginSessionIfNeeded(networkManager);
            MaintainCompatibility(networkManager);
        }

        public void OnClientTick(PlayerInput playerInput)
        {
            if (!InputGuardConstants.EnableServerStaleMoveInputPolicy || playerInput == null || !playerInput.IsOwner)
            {
                return;
            }

            if (!IsConnectedToCompatibleServer())
            {
                return;
            }

            Vector2 moveInput = playerInput.MoveInput.ClientValue;
            if (IsNeutralMove(moveInput))
            {
                return;
            }

            ulong ownerClientId = playerInput.OwnerClientId;
            ClientMoveHeartbeatState state;
            if (!clientMoveHeartbeatStates.TryGetValue(ownerClientId, out state))
            {
                state = new ClientMoveHeartbeatState
                {
                    LastSentTime = -999f
                };
                clientMoveHeartbeatStates.Add(ownerClientId, state);
            }

            float now = Time.realtimeSinceStartup;
            if (now - state.LastSentTime < InputGuardConstants.MoveInputHeartbeatIntervalSeconds)
            {
                return;
            }

            state.LastSentTime = now;
            state.Sequence++;

            short x = NetworkingUtils.CompressFloatToShort(moveInput.x, -1f, 1f);
            short y = NetworkingUtils.CompressFloatToShort(moveInput.y, -1f, 1f);

            NetworkManager networkManager = NetworkManager.Singleton;
            if (networkManager != null && networkManager.IsServer && networkManager.IsClient)
            {
                RefreshMoveHeartbeat(ownerClientId, x, y);
                return;
            }

            SendMoveHeartbeat(state.Sequence, x, y);
        }

        public void RecordServerMoveInput(PlayerInput playerInput, short x, short y)
        {
            NetworkManager networkManager = NetworkManager.Singleton;
            if (!InputGuardConstants.EnableServerStaleMoveInputPolicy || networkManager == null || !networkManager.IsServer || playerInput == null)
            {
                return;
            }

            ulong ownerClientId = playerInput.OwnerClientId;
            if (!IsClientCompatible(ownerClientId))
            {
                return;
            }

            MoveFreshnessState state;
            if (!serverMoveStates.TryGetValue(ownerClientId, out state))
            {
                state = new MoveFreshnessState();
                serverMoveStates.Add(ownerClientId, state);
            }

            state.X = x;
            state.Y = y;
            state.LastFreshTime = Time.realtimeSinceStartup;
        }

        public bool TryApplyStaleMoveOverride(PlayerBody playerBody, out MoveInputOverrideState overrideState)
        {
            overrideState = default(MoveInputOverrideState);

            NetworkManager networkManager = NetworkManager.Singleton;
            if (!InputGuardConstants.EnableServerStaleMoveInputPolicy || networkManager == null || !networkManager.IsServer || playerBody == null)
            {
                return false;
            }

            Player player = playerBody.Player;
            if (!player)
            {
                return false;
            }

            PlayerInput playerInput = player.PlayerInput;
            if (!playerInput)
            {
                return false;
            }

            ulong ownerClientId = playerInput.OwnerClientId;
            if (!IsClientCompatible(ownerClientId))
            {
                return false;
            }

            Vector2 moveInput = playerInput.MoveInput.ServerValue;
            if (IsNeutralMove(moveInput))
            {
                return false;
            }

            MoveFreshnessState freshnessState;
            if (!serverMoveStates.TryGetValue(ownerClientId, out freshnessState))
            {
                return false;
            }

            if (Time.realtimeSinceStartup - freshnessState.LastFreshTime <= InputGuardConstants.MoveInputHardNeutralSeconds)
            {
                return false;
            }

            overrideState = new MoveInputOverrideState
            {
                IsApplied = true,
                PlayerInput = playerInput,
                OriginalValue = moveInput
            };
            playerInput.MoveInput.ServerValue = Vector2.zero;
            return true;
        }

        public void RestoreStaleMoveOverride(MoveInputOverrideState overrideState)
        {
            if (!overrideState.IsApplied || !overrideState.PlayerInput)
            {
                return;
            }

            overrideState.PlayerInput.MoveInput.ServerValue = overrideState.OriginalValue;
        }

        public bool TryHandleClientBladeInput(PlayerInput playerInput, sbyte value)
        {
            if (!InputGuardConstants.EnableUnreliableBladeAngleInput || playerInput == null || !playerInput.IsOwner)
            {
                return false;
            }

            if (!IsConnectedToCompatibleServer())
            {
                return false;
            }

            ulong ownerClientId = playerInput.OwnerClientId;
            ushort sequence = GetNextClientBladeSequence(ownerClientId);
            sbyte clampedValue = ClampBladeAngle(playerInput, value);

            NetworkManager networkManager = NetworkManager.Singleton;
            if (networkManager != null && networkManager.IsServer && networkManager.IsClient)
            {
                AcceptServerBladeInput(ownerClientId, sequence, clampedValue);
                playerInput.BladeAngleInput.ServerValue = clampedValue;
                return true;
            }

            if (!SendBladeInput(sequence, clampedValue))
            {
                return false;
            }

            playerInput.BladeAngleInput.ServerValue = clampedValue;
            return true;
        }

        public bool ShouldSuppressVanillaBladeRpc(PlayerInput playerInput)
        {
            NetworkManager networkManager = NetworkManager.Singleton;
            if (!InputGuardConstants.EnableUnreliableBladeAngleInput || trustedVanillaBladeRelayDepth > 0 || networkManager == null || !networkManager.IsServer || playerInput == null)
            {
                return false;
            }

            return IsClientCompatible(playerInput.OwnerClientId);
        }

        private void SwitchNetworkManager(NetworkManager networkManager)
        {
            UnregisterMessageHandlers();
            registeredNetworkManager = networkManager;
            ResetSessionState();
            EnsureMessageHandlersRegistered(networkManager);
        }

        private void EnsureMessageHandlersRegistered(NetworkManager networkManager)
        {
            if (areMessageHandlersRegistered || networkManager == null || networkManager.CustomMessagingManager == null)
            {
                return;
            }

            networkManager.CustomMessagingManager.RegisterNamedMessageHandler(InputGuardConstants.HelloMessageName, OnHelloMessage);
            networkManager.CustomMessagingManager.RegisterNamedMessageHandler(InputGuardConstants.MoveHeartbeatMessageName, OnMoveHeartbeatMessage);
            networkManager.CustomMessagingManager.RegisterNamedMessageHandler(InputGuardConstants.BladeInputMessageName, OnBladeInputMessage);
            networkManager.CustomMessagingManager.RegisterNamedMessageHandler(InputGuardConstants.BladeRelayMessageName, OnBladeRelayMessage);
            areMessageHandlersRegistered = true;
        }

        private void UnregisterMessageHandlers()
        {
            if (!areMessageHandlersRegistered || registeredNetworkManager == null || registeredNetworkManager.CustomMessagingManager == null)
            {
                areMessageHandlersRegistered = false;
                return;
            }

            try
            {
                registeredNetworkManager.CustomMessagingManager.UnregisterNamedMessageHandler(InputGuardConstants.HelloMessageName);
                registeredNetworkManager.CustomMessagingManager.UnregisterNamedMessageHandler(InputGuardConstants.MoveHeartbeatMessageName);
                registeredNetworkManager.CustomMessagingManager.UnregisterNamedMessageHandler(InputGuardConstants.BladeInputMessageName);
                registeredNetworkManager.CustomMessagingManager.UnregisterNamedMessageHandler(InputGuardConstants.BladeRelayMessageName);
            }
            catch (Exception e)
            {
                Debug.LogWarning(InputGuardConstants.LogPrefix + " Failed to unregister named message handlers: " + e.Message);
            }

            areMessageHandlersRegistered = false;
        }

        private void BeginSessionIfNeeded(NetworkManager networkManager)
        {
            if (isSessionActive)
            {
                return;
            }

            ResetSessionState();
            isSessionActive = true;

            if (networkManager.IsServer && networkManager.IsClient)
            {
                MarkClientCompatible(networkManager.LocalClientId);
                isServerCompatible = true;
            }
        }

        private void ResetSessionState()
        {
            if (!isSessionActive && compatibleClientIds.Count == 0 && !isServerCompatible)
            {
                return;
            }

            compatibleClientIds.Clear();
            serverMoveStates.Clear();
            clientMoveHeartbeatStates.Clear();
            clientBladeSequences.Clear();
            serverBladeSequences.Clear();
            clientBladeRelaySequences.Clear();
            isServerCompatible = false;
            isSessionActive = false;
            lastHelloSentTime = -999f;
        }

        private void MaintainCompatibility(NetworkManager networkManager)
        {
            if (networkManager.IsServer && networkManager.IsClient)
            {
                MarkClientCompatible(networkManager.LocalClientId);
                isServerCompatible = true;
            }

            if (!networkManager.IsClient || isServerCompatible)
            {
                return;
            }

            float now = Time.realtimeSinceStartup;
            if (now - lastHelloSentTime < InputGuardConstants.HelloRetryIntervalSeconds)
            {
                return;
            }

            lastHelloSentTime = now;
            SendHello(NetworkManager.ServerClientId);
        }

        private void OnHelloMessage(ulong senderClientId, FastBufferReader reader)
        {
            if (!reader.TryBeginRead(2))
            {
                return;
            }

            byte version;
            byte featureFlags;
            reader.ReadValueSafe<byte>(out version, default(FastBufferWriter.ForPrimitives));
            reader.ReadValueSafe<byte>(out featureFlags, default(FastBufferWriter.ForPrimitives));

            byte requiredFeatureFlags = InputGuardConstants.FeatureMovement | InputGuardConstants.FeatureBladeAngle;
            if (version != InputGuardConstants.ProtocolVersion || (featureFlags & requiredFeatureFlags) != requiredFeatureFlags)
            {
                return;
            }

            NetworkManager networkManager = NetworkManager.Singleton;
            if (networkManager == null)
            {
                return;
            }

            if (networkManager.IsServer)
            {
                MarkClientCompatible(senderClientId);
                SendHello(senderClientId);
            }

            if (networkManager.IsClient && senderClientId == NetworkManager.ServerClientId)
            {
                isServerCompatible = true;
            }
        }

        private void OnMoveHeartbeatMessage(ulong senderClientId, FastBufferReader reader)
        {
            NetworkManager networkManager = NetworkManager.Singleton;
            if (!InputGuardConstants.EnableServerStaleMoveInputPolicy || networkManager == null || !networkManager.IsServer || !IsClientCompatible(senderClientId))
            {
                return;
            }

            if (!reader.TryBeginRead(6))
            {
                return;
            }

            ushort sequence;
            short x;
            short y;
            reader.ReadValueSafe<ushort>(out sequence, default(FastBufferWriter.ForPrimitives));
            reader.ReadValueSafe<short>(out x, default(FastBufferWriter.ForPrimitives));
            reader.ReadValueSafe<short>(out y, default(FastBufferWriter.ForPrimitives));

            RefreshMoveHeartbeat(senderClientId, x, y);
        }

        private void OnBladeInputMessage(ulong senderClientId, FastBufferReader reader)
        {
            NetworkManager networkManager = NetworkManager.Singleton;
            if (!InputGuardConstants.EnableUnreliableBladeAngleInput || networkManager == null || !networkManager.IsServer || !IsClientCompatible(senderClientId))
            {
                return;
            }

            if (!reader.TryBeginRead(3))
            {
                return;
            }

            ushort sequence;
            sbyte bladeAngle;
            reader.ReadValueSafe<ushort>(out sequence, default(FastBufferWriter.ForPrimitives));
            reader.ReadValueSafe<sbyte>(out bladeAngle, default(FastBufferWriter.ForPrimitives));

            AcceptServerBladeInput(senderClientId, sequence, bladeAngle);
        }

        private void OnBladeRelayMessage(ulong senderClientId, FastBufferReader reader)
        {
            NetworkManager networkManager = NetworkManager.Singleton;
            if (!InputGuardConstants.EnableUnreliableBladeAngleInput || networkManager == null || !networkManager.IsClient || senderClientId != NetworkManager.ServerClientId)
            {
                return;
            }

            if (!reader.TryBeginRead(11))
            {
                return;
            }

            ulong ownerClientId;
            ushort sequence;
            sbyte bladeAngle;
            reader.ReadValueSafe<ulong>(out ownerClientId, default(FastBufferWriter.ForPrimitives));
            reader.ReadValueSafe<ushort>(out sequence, default(FastBufferWriter.ForPrimitives));
            reader.ReadValueSafe<sbyte>(out bladeAngle, default(FastBufferWriter.ForPrimitives));

            SequenceState sequenceState;
            if (!clientBladeRelaySequences.TryGetValue(ownerClientId, out sequenceState))
            {
                sequenceState = new SequenceState();
                clientBladeRelaySequences.Add(ownerClientId, sequenceState);
            }

            if (!sequenceState.Accept(sequence))
            {
                return;
            }

            PlayerInput playerInput = GetPlayerInput(ownerClientId);
            if (!playerInput)
            {
                return;
            }

            playerInput.BladeAngleInput.ServerValue = ClampBladeAngle(playerInput, bladeAngle);
        }

        private void AcceptServerBladeInput(ulong ownerClientId, ushort sequence, sbyte bladeAngle)
        {
            PlayerInput playerInput = GetPlayerInput(ownerClientId);
            if (!playerInput)
            {
                return;
            }

            SequenceState sequenceState;
            if (!serverBladeSequences.TryGetValue(ownerClientId, out sequenceState))
            {
                sequenceState = new SequenceState();
                serverBladeSequences.Add(ownerClientId, sequenceState);
            }

            if (!sequenceState.Accept(sequence))
            {
                return;
            }

            sbyte clampedBladeAngle = ClampBladeAngle(playerInput, bladeAngle);
            playerInput.BladeAngleInput.ServerValue = clampedBladeAngle;

            RelayBladeInputToCompatibleClients(ownerClientId, sequence, clampedBladeAngle);
            RelayBladeInputToVanillaClients(playerInput, ownerClientId, clampedBladeAngle);
        }

        private void RelayBladeInputToCompatibleClients(ulong ownerClientId, ushort sequence, sbyte bladeAngle)
        {
            NetworkManager networkManager = NetworkManager.Singleton;
            if (networkManager == null || networkManager.CustomMessagingManager == null)
            {
                return;
            }

            List<ulong> targetClientIds = new List<ulong>();
            foreach (ulong clientId in networkManager.ConnectedClientsIds)
            {
                if (clientId == ownerClientId)
                {
                    continue;
                }

                if (IsClientCompatible(clientId))
                {
                    targetClientIds.Add(clientId);
                }
            }

            if (targetClientIds.Count == 0)
            {
                return;
            }

            using (FastBufferWriter writer = new FastBufferWriter(11, Allocator.Temp, 11))
            {
                writer.WriteValueSafe<ulong>(ownerClientId, default(FastBufferWriter.ForPrimitives));
                writer.WriteValueSafe<ushort>(sequence, default(FastBufferWriter.ForPrimitives));
                writer.WriteValueSafe<sbyte>(bladeAngle, default(FastBufferWriter.ForPrimitives));
                networkManager.CustomMessagingManager.SendNamedMessage(InputGuardConstants.BladeRelayMessageName, targetClientIds, writer, NetworkDelivery.Unreliable);
            }
        }

        private void RelayBladeInputToVanillaClients(PlayerInput playerInput, ulong ownerClientId, sbyte bladeAngle)
        {
            NetworkManager networkManager = NetworkManager.Singleton;
            if (networkManager == null || playerInput == null)
            {
                return;
            }

            ulong[] targetClientIds = networkManager.ConnectedClientsIds
                .Where(clientId => clientId != ownerClientId && !IsClientCompatible(clientId))
                .ToArray();

            if (targetClientIds.Length == 0)
            {
                return;
            }

            trustedVanillaBladeRelayDepth++;
            try
            {
                playerInput.Server_BladeAngleInputRpc(bladeAngle, playerInput.RpcTarget.Group(targetClientIds, RpcTargetUse.Temp));
            }
            finally
            {
                trustedVanillaBladeRelayDepth--;
            }
        }

        private void RefreshMoveHeartbeat(ulong ownerClientId, short x, short y)
        {
            MoveFreshnessState state;
            if (!serverMoveStates.TryGetValue(ownerClientId, out state))
            {
                return;
            }

            if (state.X != x || state.Y != y)
            {
                return;
            }

            state.LastFreshTime = Time.realtimeSinceStartup;
        }

        private bool SendHello(ulong clientId)
        {
            NetworkManager networkManager = NetworkManager.Singleton;
            if (networkManager == null || networkManager.CustomMessagingManager == null)
            {
                return false;
            }

            using (FastBufferWriter writer = new FastBufferWriter(2, Allocator.Temp, 2))
            {
                byte version = InputGuardConstants.ProtocolVersion;
                byte featureFlags = InputGuardConstants.FeatureFlags;
                writer.WriteValueSafe<byte>(version, default(FastBufferWriter.ForPrimitives));
                writer.WriteValueSafe<byte>(featureFlags, default(FastBufferWriter.ForPrimitives));
                networkManager.CustomMessagingManager.SendNamedMessage(InputGuardConstants.HelloMessageName, clientId, writer, NetworkDelivery.Reliable);
            }

            return true;
        }

        private bool SendMoveHeartbeat(ushort sequence, short x, short y)
        {
            NetworkManager networkManager = NetworkManager.Singleton;
            if (networkManager == null || networkManager.CustomMessagingManager == null)
            {
                return false;
            }

            using (FastBufferWriter writer = new FastBufferWriter(6, Allocator.Temp, 6))
            {
                writer.WriteValueSafe<ushort>(sequence, default(FastBufferWriter.ForPrimitives));
                writer.WriteValueSafe<short>(x, default(FastBufferWriter.ForPrimitives));
                writer.WriteValueSafe<short>(y, default(FastBufferWriter.ForPrimitives));
                networkManager.CustomMessagingManager.SendNamedMessage(InputGuardConstants.MoveHeartbeatMessageName, NetworkManager.ServerClientId, writer, NetworkDelivery.Unreliable);
            }

            return true;
        }

        private bool SendBladeInput(ushort sequence, sbyte bladeAngle)
        {
            NetworkManager networkManager = NetworkManager.Singleton;
            if (networkManager == null || networkManager.CustomMessagingManager == null)
            {
                return false;
            }

            using (FastBufferWriter writer = new FastBufferWriter(3, Allocator.Temp, 3))
            {
                writer.WriteValueSafe<ushort>(sequence, default(FastBufferWriter.ForPrimitives));
                writer.WriteValueSafe<sbyte>(bladeAngle, default(FastBufferWriter.ForPrimitives));
                networkManager.CustomMessagingManager.SendNamedMessage(InputGuardConstants.BladeInputMessageName, NetworkManager.ServerClientId, writer, NetworkDelivery.Unreliable);
            }

            return true;
        }

        private bool IsConnectedToCompatibleServer()
        {
            NetworkManager networkManager = NetworkManager.Singleton;
            if (networkManager == null || !networkManager.IsListening)
            {
                return false;
            }

            if (networkManager.IsServer && networkManager.IsClient)
            {
                return true;
            }

            return networkManager.IsClient && isServerCompatible;
        }

        private bool IsClientCompatible(ulong clientId)
        {
            return compatibleClientIds.Contains(clientId);
        }

        private void MarkClientCompatible(ulong clientId)
        {
            compatibleClientIds.Add(clientId);
        }

        private PlayerInput GetPlayerInput(ulong ownerClientId)
        {
            PlayerManager playerManager = PlayerManager.Instance;
            if (!playerManager)
            {
                return null;
            }

            Player player = playerManager.GetPlayerByClientId(ownerClientId);
            if (!player)
            {
                return null;
            }

            return player.PlayerInput;
        }

        private ushort GetNextClientBladeSequence(ulong ownerClientId)
        {
            ushort sequence;
            clientBladeSequences.TryGetValue(ownerClientId, out sequence);
            sequence++;
            clientBladeSequences[ownerClientId] = sequence;
            return sequence;
        }

        private static bool IsNeutralMove(Vector2 moveInput)
        {
            return Mathf.Abs(moveInput.x) <= InputGuardConstants.MoveInputNeutralThreshold &&
                   Mathf.Abs(moveInput.y) <= InputGuardConstants.MoveInputNeutralThreshold;
        }

        private static sbyte ClampBladeAngle(PlayerInput playerInput, sbyte value)
        {
            return (sbyte)Mathf.Clamp(value, playerInput.MinimumBladeAngle, playerInput.MaximumBladeAngle);
        }

        private sealed class MoveFreshnessState
        {
            public short X;
            public short Y;
            public float LastFreshTime;
        }

        private sealed class ClientMoveHeartbeatState
        {
            public ushort Sequence;
            public float LastSentTime;
        }

        private sealed class SequenceState
        {
            private bool hasValue;
            private ushort value;

            public bool Accept(ushort incoming)
            {
                if (!hasValue)
                {
                    hasValue = true;
                    value = incoming;
                    return true;
                }

                if (!IsNewer(incoming, value))
                {
                    return false;
                }

                value = incoming;
                return true;
            }

            private static bool IsNewer(ushort incoming, ushort previous)
            {
                return incoming != previous && (ushort)(incoming - previous) < 32768;
            }
        }
    }

    internal struct MoveInputOverrideState
    {
        public bool IsApplied;
        public PlayerInput PlayerInput;
        public Vector2 OriginalValue;
    }
}
