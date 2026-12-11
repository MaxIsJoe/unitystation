using System.Collections.Generic;
using System.Linq;
using Mirror;
using UnityEngine;
using US13.Managers.MatrixManager;
using US13.Messages.Server;
using US13.Player;
using US13.Shuttles;
using US13.Tilemaps.Behaviours.Layers;
using US13.Tilemaps.Behaviours.Meta;

namespace US13.Core.Networking
{
	internal sealed class TileBubbling
	{
		internal const int ChunkSize = ChunkedTileMap<TileLocation>.ChunkSize;
		private const int MaximumNearbyChunks = 64;
		private const float OtherMatrixRange = 32f;

		private readonly Dictionary<NetworkConnectionToClient, ClientChunks> clients = new();
		private int nearbyChunks;

		private sealed class ClientChunks
		{
			public HashSet<(uint Matrix, Vector3Int Origin)> Loaded = new();
			public readonly Dictionary<uint, BoundsInt> Shells = new();
		}

		internal void Configure(int chunkCount)
		{
			clients.Clear();
			nearbyChunks = Mathf.Clamp(chunkCount, 0, MaximumNearbyChunks);
		}

		internal static Vector3Int ChunkOrigin(Vector3Int cell)
		{
			return new Vector3Int(Mathf.FloorToInt((float)cell.x / ChunkSize) * ChunkSize,
			                      Mathf.FloorToInt((float)cell.y / ChunkSize) * ChunkSize, 0);
		}

		internal static IEnumerable<(uint Matrix, Vector3Int Origin)> SelectNearbyChunks(
			IEnumerable<(uint Matrix, Vector3Int Origin, float Distance)> candidates,
			(uint Matrix, Vector3Int Origin)? currentChunk, int count)
		{
			// Keep the current chunk's eight neighbors ahead of farther rings and other matrices.
			// Ranking by distance alone can trade a neighbor for a second-ring chunk near a corner.
			return candidates
				.OrderByDescending(chunk => currentChunk is { } center && chunk.Matrix == center.Matrix &&
					Mathf.Abs(chunk.Origin.x - center.Origin.x) <= ChunkSize &&
					Mathf.Abs(chunk.Origin.y - center.Origin.y) <= ChunkSize)
				.ThenBy(chunk => chunk.Distance)
				.ThenBy(chunk => chunk.Matrix)
				.ThenBy(chunk => chunk.Origin.x)
				.ThenBy(chunk => chunk.Origin.y)
				.Take(count)
				.Select(chunk => (chunk.Matrix, chunk.Origin));
		}

		internal void Refresh()
		{
			if (MatrixManager.Instance == null) return;

			foreach (var connection in clients.Keys.Where(conn => !NetworkServer.connections.ContainsKey(conn.connectionId)).ToArray())
			{
				clients.Remove(connection);
			}

			foreach (var connection in NetworkServer.connections.Values)
			{
				if (!connection.isReady || !CustomInterestManagement.StreamsTo(connection)) continue;
				if (!clients.TryGetValue(connection, out var state))
				{
					state = new ClientChunks();
					clients.Add(connection, state);
				}
				RefreshClient(connection, state);
			}
		}

		private void RefreshClient(NetworkConnectionToClient connection, ClientChunks state)
		{
			PlayerScript player = CustomInterestManagement.GetPlayer(connection);
			Matrix currentMatrix = player == null ? null : player.RegisterPlayer?.Matrix;
			Vector3 view = player == null ? Vector3.zero : CustomInterestManagement.ViewPosition(player);
			var matrices = new Dictionary<uint, MetaTileMap>();
			var candidates = new List<(uint Matrix, Vector3Int Origin, float Distance)>();
			var selected = new HashSet<(uint Matrix, Vector3Int Origin)>();
			(uint Matrix, Vector3Int Origin)? currentChunk = null;

			foreach (var info in MatrixManager.Instance.ActiveMatricesList)
			{
				Matrix matrix = info.Matrix;
				if (matrix == null || matrix.IsSpaceMatrix) continue;
				var identity = matrix.NetworkedMatrix.MatrixSync.netIdentity;

				if (identity.observers.ContainsKey(connection.connectionId) == false) continue;

				MetaTileMap map = matrix.MetaTileMap;
				matrices.Add(identity.netId, map);

				BetterBoundsInt bounds = map.GetLocalBounds();
				var shell = new BoundsInt(bounds.Minimum, bounds.Maximum - bounds.Minimum + Vector3Int.one);

				if (!state.Shells.TryGetValue(identity.netId, out var previousShell) || !previousShell.Equals(shell))
				{
					TileBubbleMessage.SendShell(connection, identity.netId, shell);
					state.Shells[identity.netId] = shell;
				}
				if (player == null) continue;

				Vector3Int cell = map.WorldToCell(view);
				Vector3Int center = ChunkOrigin(cell);

				if (matrix == currentMatrix)
				{
					currentChunk = (identity.netId, center);
					selected.Add(currentChunk.Value);
				}

				Vector3Int min = ChunkOrigin(bounds.Minimum);
				Vector3Int max = ChunkOrigin(bounds.Maximum);

				int search = matrix == currentMatrix ? nearbyChunks : 2;

				for (int x = Mathf.Max(min.x, center.x - search * ChunkSize);
				     x <= Mathf.Min(max.x, center.x + search * ChunkSize); x += ChunkSize)
				{
					for (int y = Mathf.Max(min.y, center.y - search * ChunkSize);
					     y <= Mathf.Min(max.y, center.y + search * ChunkSize); y += ChunkSize)
					{
						var origin = new Vector3Int(x, y, 0);
						if (selected.Contains((identity.netId, origin))) continue;
						var nearest = new Vector3Int(Mathf.Clamp(cell.x, x, x + ChunkSize - 1),
							Mathf.Clamp(cell.y, y, y + ChunkSize - 1), 0);
						float dx = cell.x - nearest.x;
						float dy = cell.y - nearest.y;
						float distance = dx * dx + dy * dy;
						if (matrix != currentMatrix && distance > OtherMatrixRange * OtherMatrixRange) continue;
						candidates.Add((identity.netId, origin, distance));
					}
				}
			}

			selected.UnionWith(SelectNearbyChunks(candidates, currentChunk, nearbyChunks));

			foreach (var chunk in selected)
			{
				if (state.Loaded.Contains(chunk)) continue;
				var snapshot = matrices[chunk.Matrix].GetBubblingChunk(chunk.Origin);
				TileBubbleMessage.SendLoad(connection, chunk.Matrix, chunk.Origin);
				UpdateTileMessage.SendChanges(chunk.Matrix, connection, snapshot);
				matrices[chunk.Matrix].matrix.MetaDataLayer.SendBubblingChunk(connection, chunk.Origin);
			}

			foreach (var chunk in state.Loaded)
			{
				if (!selected.Contains(chunk) && matrices.ContainsKey(chunk.Matrix))
				{
					TileBubbleMessage.SendUnload(connection, chunk.Matrix, chunk.Origin);
				}
			}

			state.Loaded = selected;
			foreach (uint matrixId in state.Shells.Keys.Where(id => !matrices.ContainsKey(id)).ToArray())
			{
				state.Shells.Remove(matrixId);
			}
		}

		internal void SendChanges(Matrix matrix, TileChangeList changes)
		{
			uint netId = matrix.NetworkedMatrix.MatrixSync.netId;
			foreach (var entry in clients)
			{
				if (!entry.Key.isReady) continue;
				var deltas = changes.List.Where(
				                                change => entry.Value.Loaded.Contains(
				                                 (netId, ChunkOrigin(change.position)
				                                 ))
				                                )
					.Select(change => new UpdateTileMessage.DelayedData(change));
				UpdateTileMessage.SendChanges(netId, entry.Key, deltas);
			}
		}

		internal bool ObservesCell(NetworkConnectionToClient connection, uint matrix, Vector3Int cell)
		{
			return clients.TryGetValue(connection, out var state) && state.Loaded.Contains((matrix, ChunkOrigin(cell)));
		}
	}
}
