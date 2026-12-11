using Mirror;
using UnityEngine;
using US13.Managers.NetworkManagement;
using US13.Shuttles;

namespace US13.Messages.Server
{
	public sealed class TileBubbleMessage : ServerMessage<TileBubbleMessage.NetMessage>
	{
		public enum Operation : byte
		{
			Shell,
			Load,
			Unload
		}

		public struct NetMessage : NetworkMessage
		{
			public uint MatrixId;
			public Operation Change;
			public Vector3Int Position;
			public Vector3Int Size;
		}

		public override void Process(NetMessage msg)
		{
			if (CustomNetworkManager.IsServer) return;
			if (!NetworkClient.spawned.TryGetValue(msg.MatrixId, out var identity)) return;
			var map = identity.GetComponent<MatrixSync>().NetworkedMatrix.matrix.MetaTileMap;
			switch (msg.Change)
			{
				case Operation.Shell:
					map.SetBubblingBounds(new BoundsInt(msg.Position, msg.Size));
					break;
				case Operation.Load:
					map.LoadBubblingChunk(msg.Position);
					break;
				case Operation.Unload:
					map.UnloadBubblingChunk(msg.Position);
					break;
			}
		}

		internal static void SendShell(NetworkConnection connection, uint matrix, BoundsInt bounds)
		{
			SendTo(connection, new NetMessage
			{
				MatrixId = matrix, Change = Operation.Shell, Position = bounds.position, Size = bounds.size
			});
		}

		internal static void SendLoad(NetworkConnection connection, uint matrix, Vector3Int origin)
		{
			SendTo(connection, new NetMessage { MatrixId = matrix, Change = Operation.Load, Position = origin });
		}

		internal static void SendUnload(NetworkConnection connection, uint matrix, Vector3Int origin)
		{
			SendTo(connection, new NetMessage { MatrixId = matrix, Change = Operation.Unload, Position = origin });
		}
	}
}
