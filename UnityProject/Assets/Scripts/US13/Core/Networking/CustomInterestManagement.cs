using System.Collections.Generic;
using Mirror;
using UnityEngine;
using US13.Core.Sprite_Handler;
using US13.Managers;
using US13.Objects;
using US13.Player;
using US13.Systems.Ai;
using US13.Tilemaps.Behaviours.Layers;
using US13.Tilemaps.Behaviours.Meta;
using US13.Tilemaps.Behaviours.Objects;
using UnityEngine.SceneManagement;

namespace US13.Core.Networking
{
	public class CustomInterestManagement : InterestManagement
	{
		public static bool BubblingEnabled { get; private set; }

		private readonly TileBubbling tiles = new TileBubbling();
		private readonly HashSet<int> previousObservers = new();
		private readonly Dictionary<NetworkIdentity, RegisterTile> spatialIdentities = new();
		private readonly Dictionary<NetworkConnectionToClient, (Vector3 Position, bool UsesCameras)> views = new();
		private float nextRefresh;
		private float objectRangeSquared;
		private float observerExitRangeSquared;

		public void Configure(GameConfig config)
		{
			BubblingEnabled = config?.BubblingEnabled == true;
			float range = config?.BubblingObjectRange ?? 32f;
			if (!(range > 0f) || float.IsInfinity(range)) range = 32f;
			objectRangeSquared = range * range;
			// Keep an existing observer through small corrections at the bubble boundary.
			float exitRange = range + Mathf.Min(range * 0.25f, 4f);
			observerExitRangeSquared = exitRange * exitRange;
			tiles.Configure(config?.BubblingNearbyChunks ?? 4);
			spatialIdentities.Clear();
			views.Clear();
			nextRefresh = 0f;
		}

		public static bool StreamsTo(NetworkConnectionToClient connection)
		{
			return BubblingEnabled && connection != NetworkServer.localConnection;
		}

		public static bool HasLoadedScene(NetworkConnectionToClient connection, Scene scene)
		{
			return scene == SceneManager.GetActiveScene() ||
			       NetworkServer.observerSceneList.TryGetValue(connection, out var scenes) && scenes.Contains(scene);
		}

		public override bool OnCheckObserver(NetworkIdentity identity, NetworkConnectionToClient conn)
		{
			if (!StreamsTo(conn)) return true;
			if (identity.connectionToClient == conn) return true;
			if (identity.visibility == Visibility.ForceHidden) return false;
			if (identity.visibility == Visibility.ForceShown ||
			    !spatialIdentities.TryGetValue(identity, out var tile))
			{
				return HasLoadedScene(conn, identity.gameObject.scene);
			}

			if (!HasLoadedScene(conn, identity.gameObject.scene) ||
			    (tile.Matrix != null && !HasLoadedScene(conn, tile.Matrix.gameObject.scene))) return false;

			bool alreadyObserving = identity.observers.ContainsKey(conn.connectionId);
			if (!views.TryGetValue(conn, out var view))
			{
				var player = GetPlayer(conn);
				// A control transfer can briefly have no player position.
				if (player == null) return alreadyObserving;
				view = (ViewPosition(player), player.GetComponent<AiPlayer>() != null);
			}
			// AI players need camera identities to switch their view across the station.
			var physics = tile.ObjectPhysics;
			var position = physics.HasComponent ? physics.Component.OfficialPosition : identity.transform.position;
			float rangeSquared = alreadyObserving ? observerExitRangeSquared : objectRangeSquared;
			return ((Vector2)(position - view.Position)).sqrMagnitude <= rangeSquared ||
			       (view.UsesCameras && identity.GetComponent<SecurityCamera>() != null);
		}

		internal static PlayerScript GetPlayer(NetworkConnectionToClient conn)
		{
			var playerInfo = PlayerList.Instance == null ? null : PlayerList.Instance.GetOnline(conn);
			var controlled = playerInfo?.Mind?.CurrentlyControllingObject;
			if (controlled != null && controlled.TryGetComponent<PlayerScript>(out var currentPlayer)) return currentPlayer;
			if (playerInfo?.Script is { } body && body != null) return body;
			if (conn.identity != null && conn.identity.TryGetComponent<PlayerScript>(out var player)) return player;
			return null;
		}

		internal static Vector3 ViewPosition(PlayerScript player)
		{
			if (player.TryGetComponent<AiPlayer>(out var ai) && ai.CameraLocation != null) return ai.CameraLocation.position;
			return player.ObjectPhysics == null ? player.transform.position : player.ObjectPhysics.OfficialPosition;
		}

		public override void OnRebuildObservers(NetworkIdentity identity, HashSet<NetworkConnectionToClient> newObservers)
		{
			foreach (var conn in NetworkServer.observerSceneList.Keys)
			{
				if (conn != null && OnCheckObserver(identity, conn)) newObservers.Add(conn);
			}
		}

		public override void OnSpawned(NetworkIdentity identity)
		{
			// Matrix roots and managers are observed for the lifetime of their loaded scene.
			if (BubblingEnabled && identity.TryGetComponent<RegisterTile>(out var tile))
			{
				spatialIdentities[identity] = tile;
			}
		}

		public override void OnDestroyed(NetworkIdentity identity)
		{
			spatialIdentities.Remove(identity);
		}

		public override void Rebuild(NetworkIdentity identity, bool initialize)
		{
			var sprites = SpriteHandlerManager.Instance;
			if (!BubblingEnabled || sprites == null || !SpriteHandlerManager.PresentSprites.ContainsKey(identity))
			{
				base.Rebuild(identity, initialize);
				return;
			}

			previousObservers.Clear();
			previousObservers.UnionWith(identity.observers.Keys);
			base.Rebuild(identity, initialize);
			foreach (var observer in identity.observers.Values)
			{
				if (StreamsTo(observer) && !previousObservers.Contains(observer.connectionId))
				{
					sprites.SendObserverState(identity, observer);
				}
			}
		}

		internal void AddSceneObserver(NetworkIdentity identity, NetworkConnectionToClient connection)
		{
			if (StreamsTo(connection) && !OnCheckObserver(identity, connection)) return;
			bool newlyObserved = !identity.observers.ContainsKey(connection.connectionId);
			identity.AddPlayerObserver(connection);
			if (newlyObserved && StreamsTo(connection))
			{
				SpriteHandlerManager.Instance?.SendObserverState(identity, connection);
			}
		}

		public void SendTileChanges(Matrix matrix, TileChangeList changes)
		{
			tiles.SendChanges(matrix, changes);
		}

		internal bool ObservesCell(NetworkConnectionToClient connection, uint matrix, Vector3Int cell)
		{
			return tiles.ObservesCell(connection, matrix, cell);
		}

		private void LateUpdate()
		{
			if (!BubblingEnabled || !NetworkServer.active || Time.unscaledTime < nextRefresh) return;
			nextRefresh = Time.unscaledTime + 0.25f;
			tiles.Refresh();
			foreach (var conn in NetworkServer.observerSceneList.Keys)
			{
				if (conn == null || !conn.isReady || !StreamsTo(conn)) continue;
				var player = GetPlayer(conn);
				if (player != null) views[conn] = (ViewPosition(player), player.GetComponent<AiPlayer>() != null);
			}

			try
			{
				foreach (var identity in spatialIdentities.Keys)
				{
					if (identity != null) NetworkServer.RebuildObservers(identity, false);
				}
			}
			finally
			{
				views.Clear();
			}
		}

		public override void SetHostVisibility(NetworkIdentity identity, bool visible)
		{
			// The host renders the shared server scene.
		}
	}
}
