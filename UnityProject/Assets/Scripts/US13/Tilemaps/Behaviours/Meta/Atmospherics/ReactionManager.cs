using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Logs;
using UnityEngine;
using UnityEngine.Profiling;
using US13.Health;
using US13.Managers.MatrixManager;
using US13.Managers.NetworkManagement;
using US13.Managers.UpdateManager;
using US13.Messages.Server;
using US13.Tilemaps.Behaviours.Layers;
using US13.Tilemaps.Behaviours.Meta.Atmospherics.Data;
using US13.Tilemaps.Behaviours.Meta.Atmospherics.Data.Reactions;
using US13.Tilemaps.Behaviours.Meta.Utils;
using US13.Tilemaps.Behaviours.Objects;
using US13.Tilemaps.Utils;
using Random = UnityEngine.Random;

namespace US13.Tilemaps.Behaviours.Meta.Atmospherics
{
	/// <summary>
	/// Handles performing the various reactions that can occur in atmospherics simulation.
	/// </summary>
	public class ReactionManager : MonoBehaviour
	{
		private readonly float RollingAverageN = 50;
		private readonly float PushMultiplier = 4;

		private GameObject fireLight = null;
		public GameObject FireLightPrefab => fireLight;

		private TileChangeManager tileChangeManager;
		public TileChangeManager TileChangeManager => tileChangeManager;
		private MetaDataLayer metaDataLayer;
		private Matrix matrix;

		private ConcurrentDictionary<Vector3Int, MetaDataNode> hotspots;
		private readonly List<MetaDataNode> winds = new List<MetaDataNode>();

		private readonly object hotspotQueueLock = new object();
		private List<(MetaDataNode node, float temperature)> hotspotsToAdd = new();
		private List<(MetaDataNode node, float temperature)> ignitionBatch = new();
		private List<(MetaDataNode node, bool canMix)> fireNeighbours = new(4);
		private List<MetaDataNode> hotspotsToRemove = new List<MetaDataNode>();
		private List<MetaDataNode> hotspotBatch = new List<MetaDataNode>();
		private TilemapDamage[] tilemapDamages;

		private float timePassed;
		private int pendingFireTicks;
		private int reactionTick;

		private readonly List<MetaDataNode> activeWindEffectSpots = new List<MetaDataNode>(30);
		private readonly List<WindEffectData> windEffectNodes = new List<WindEffectData>(30);

		private const float WindParticleBlockTime = 3f;
		private const float MINIMUM_AMOUNT_OF_DAMPNESS_IN_THE_AIR = 0.25f;


		public enum WindStrength
		{
			SOUND_ONLY = 3, //TODO : Add wind noise.
			WEAK = 6, //Tile changes
			STRONG = 9, //Garbage room/pipes wind
			SPACE_VACUUM = 12 //Broken window or open airlock to the vast vacuum of space.
		}

		/// <summary>
		/// reused when applying exposures to lots of tiles to avoid creating GC from
		/// lambdas.
		/// </summary>
		private readonly ApplyExposure applyExposure = new ApplyExposure();


		private void Awake()
		{
			tileChangeManager = GetComponentInParent<TileChangeManager>();
			metaDataLayer = GetComponent<MetaDataLayer>();
			matrix = GetComponent<Matrix>();

			hotspots = new ConcurrentDictionary<Vector3Int, MetaDataNode>();
			tilemapDamages = GetComponentsInChildren<TilemapDamage>();
		}

		private void Start()
		{
			fireLight = AtmosManager.Instance.FireLight;
			AtmosManager.Instance.reactionManagerList.Add(this);
		}

		private void OnEnable()
		{
			if(CustomNetworkManager.IsServer == false) return;

			UpdateManager.Add(CallbackType.UPDATE, UpdateMe);
		}

		private void OnDisable()
		{
			if(CustomNetworkManager.IsServer == false) return;

			UpdateManager.Remove(CallbackType.UPDATE, UpdateMe);
		}

		public struct WindEffectData
		{
			public uint MatrixObject;
			public Vector3	LocalPosition;
			public Vector2	TargetVector;

			public WindEffectData(uint matrixNetId, Vector3 localPosition, Vector2 targetVector)
			{
				MatrixObject = matrixNetId;
				LocalPosition = localPosition;
				TargetVector = targetVector;
			}
		}

		private void UpdateMe()
		{
			Profiler.BeginSample("Wind Effect Time Check");

			var deltaTime = Time.deltaTime;
			for (int i = activeWindEffectSpots.Count - 1; i >= 0; i--)
			{
				var node = activeWindEffectSpots[i];
				node.windEffectTime -= deltaTime;
				if (node.windEffectTime > 0) continue;

				// Timer order doesn't matter. The last entry has already been updated.
				int last = activeWindEffectSpots.Count - 1;
				activeWindEffectSpots[i] = activeWindEffectSpots[last];
				activeWindEffectSpots.RemoveAt(last);
			}

			Profiler.EndSample();

			Profiler.BeginSample("Wind");

			windEffectNodes.Clear();

			lock (winds)
			{
				// Keep the original push order, then compact expired winds in one pass.
				bool expired = false;
				for (int i = winds.Count - 1; i >= 0; i--)
				{
					var node = winds[i];
					ProcessWindNodes(node);
					if (!node.HasWind) expired = true;
				}

				if (expired) winds.RemoveAll(node => !node.HasWind);
			}

			PlayWindEffect.SendToAll(windEffectNodes);

			Profiler.EndSample();

			Profiler.BeginSample("HotspotModify");
			ApplyHotspotChanges();

			//Do hotspot checks every 0.5 seconds
			timePassed += deltaTime;
			if (timePassed < 0.5)
			{
				Profiler.EndSample();
				return;
			}
			timePassed = 0;

			if (!hotspots.IsEmpty)
			{
				var atmos = AtmosManager.Instance;
				foreach (var entry in hotspots)
				{
					var node = entry.Value;
					atmos.UpdateNode(node);
					ExposeHotspotTiles(entry.Key, node);
				}
			}

			Interlocked.Increment(ref pendingFireTicks);
			Profiler.EndSample();
		}

		private void SpreadFire(Hotspot hotspot)
		{
			var source = hotspot.node;
			var reaction = hotspot.FlameSource;
			var temperature = hotspot.FlameTemperature;
			if (source.IsOccupied || source.IsIsolatedNode || source.IsSpace) return;
			if (!reaction.HasFuel(source.GasMixLocal) || !IsAllowedHotSpot(source, temperature)) return;

			// Reuse the atmosphere's connections, including directional window and door checks.
			fireNeighbours.Clear();
			source.AddNeighborsToList(ref fireNeighbours);
			foreach (var (neighbour, canMix) in fireNeighbours)
			{
				if (!canMix || neighbour.IsSpace || neighbour.HasHotspot) continue;
				if (!reaction.CanSpreadTo(source, neighbour)) continue;
				neighbour.ReactionManager.QueueIgnition(neighbour, temperature);
			}
		}

		private void ApplyHotspotChanges()
		{
			// Swap queues so the atmos thread can enqueue while Unity processes callbacks.
			lock (hotspotQueueLock)
			{
				if (hotspotsToAdd.Count == 0 && hotspotsToRemove.Count == 0) return;
				(ignitionBatch, hotspotsToAdd) = (hotspotsToAdd, ignitionBatch);
			}

			try
			{
				for (int i = ignitionBatch.Count - 1; i >= 0; i--)
				{
					var (node, temperature) = ignitionBatch[i];
					if (node.HasHotspot || hotspots.ContainsKey(node.LocalPosition)) continue;

					node.Hotspot = new Hotspot(node) { IgnitionTemperature = temperature };
					hotspots.TryAdd(node.LocalPosition, node);
					AtmosManager.Instance.UpdateNode(node);
					node.Hotspot.OnCreation();
				}

				lock (hotspotQueueLock)
				{
					(hotspotBatch, hotspotsToRemove) = (hotspotsToRemove, hotspotBatch);
				}

				for (int i = hotspotBatch.Count - 1; i >= 0; i--)
				{
					var position = hotspotBatch[i].LocalPosition;
					if (!hotspots.TryGetValue(position, out var affectedNode) || !affectedNode.HasHotspot) continue;

					affectedNode.Hotspot.OnRemove();
					affectedNode.Hotspot = null;
					hotspots.TryRemove(position, out _);
				}
			}
			finally
			{
				ignitionBatch.Clear();
				hotspotBatch.Clear();
			}
		}

		private void ProcessWindNodes(MetaDataNode windyNode)
		{
			var force = windyNode.WindForce;
			Vector2 direction = windyNode.WindDirection;
			windyNode.WindData[(int) PushType.Wind] = direction * force;

			if (force > (int) WindStrength.WEAK)
			{
				var registerTiles = matrix.GetRegisterTile(windyNode.LocalPosition, true);
				for (int i = 0; i < registerTiles.Count; i++)
				{
					var registerTile = registerTiles[i];

					//Quicker to get all RegisterTiles and grab the cached PushPull component from it than to get it manually using Get<>
					if (registerTile.ObjectPhysics.HasComponent == false) continue;
					var pushable = registerTile.ObjectPhysics.Component;
					if (pushable.Intangible) continue;
					if (pushable.isNotPushable || pushable.NewtonianMovement.sqrMagnitude > 0) return;

					if (!pushable.CanBeWindPushed) continue;

					float correctedForce = Mathf.Clamp(force / (int) pushable.GetSize(), 0, 30);
					pushable.NewtonianPush(direction, Random.Range((float)(correctedForce * 0.8), correctedForce),
						spinFactor: Random.Range(1, 150), inAim: null);

					if (pushable.stickyMovement && pushable.CanBeWindPushed)
					{
						pushable.NewtonianPush(direction, force * 0.15f, force * 0.05f,
							spinFactor: Random.Range(20, 150), inAim: null);
					}
				}
			}

			windyNode.WindForce = force * ((RollingAverageN - 1) / RollingAverageN);
			if (windyNode.WindForce < 0.25f)
			{
				windyNode.WindForce = 0;
				windyNode.WindDirection = Vector2Int.zero;
				windyNode.WindData[(int) PushType.Wind] = Vector2.zero;
				return;
			}

			if (windyNode.windEffectTime > 0) return;
			windyNode.windEffectTime = WindParticleBlockTime;
			activeWindEffectSpots.Add(windyNode);

			windEffectNodes.Add(new WindEffectData(windyNode.PositionMatrix.NetworkedMatrix.MatrixSync.netId,
				windyNode.LocalPosition, direction));
		}

		public void DoTick()
		{
			int elapsed = Interlocked.Exchange(ref pendingFireTicks, 0);
			if (elapsed == 0) return;

			// Spread on the atmos thread at the exposure cadence. Keep the slower
			// lifetime and colour checks at their original four-tick interval.
			reactionTick += elapsed;
			bool checkLifetime = reactionTick >= 4;
			if (checkLifetime) reactionTick = 0;
			if (hotspots.IsEmpty) return;

			// The main thread owns hotspot lifetime. A removal can race this enumeration.
			foreach (var entry in hotspots)
			{
				var node = entry.Value;
				var hotspot = node.Hotspot;
				if (hotspot == null) continue;
				if (hotspot.FlameSource != null)
				{
					SpreadFire(hotspot);
					hotspot.FlameSource = null;
					hotspot.FlameTemperature = 0;
				}

				if (!checkLifetime) continue;
				if (IsAllowedHotSpot(node))
				{
					hotspot.Process();
				}
				else
				{
					RemoveHotspot(node);
				}
			}
		}

		/// <summary>
		/// Same as ExposeHotspot but allows providing a world position and handles the conversion
		/// </summary>
		/// <param name="tileWorldPosition">World position</param>
		/// <param name="exposeTemperature">The temperature the hotspot will think it is for validation, leave to -1 for
		/// the current gas mix temperature</param>
		/// <param name="changeTemp">Will change temperature of tile to the exposeTemperature if this temperature
		/// is greater than the current gas mix temperature when true and only if the tile is on fire</param>
		public void ExposeHotspotWorldPosition(Vector2Int tileWorldPosition, float exposeTemperature = -1f, bool changeTemp = false)
		{
			ExposeHotspot(MatrixManager.WorldToLocalInt(tileWorldPosition.To3Int(), MatrixManager.Get(matrix)),
				exposeTemperature, changeTemp);
		}

		public void RemoveHotspot(MetaDataNode node)
		{
			//removal will be processed later in update
			lock (hotspotQueueLock)
			{
				hotspotsToRemove.Add(node);
			}
		}

		public void ExtinguishHotspot(Vector3Int localPosition)
		{
			if (hotspots.TryGetValue(localPosition, out var node) && node.HasHotspot)
			{
				RemoveHotspot(node);
			}
		}

		public bool HasHotspot(Vector3Int localPosition)
		{
			return hotspots.TryGetValue(localPosition, out var node) && node.HasHotspot;
		}

		/// <summary>
		/// Creates a hotspot if the tile is hot enough
		/// </summary>
		/// <param name="localPosition">Local position on the matrix</param>
		/// <param name="exposeTemperature">The temperature the hotspot will think it is for validation, leave to -1 for
		/// the current gas mix temperature</param>
		/// <param name="changeTemp">Will change temperature of tile to the exposeTemperature if this temperature
		/// is greater than the current gas mix temperature when true and only if the tile is on fire</param>
		/// <param name="doExposure">Do exposure on the tiles, do not do for non main thread calls</param>
		public void ExposeHotspot(Vector3Int localPosition, float exposeTemperature = -1f, bool changeTemp = false, bool doExposure = true)
		{
			//Try add new hotspot if we dont already have one or is null
			if (hotspots.TryGetValue(localPosition, out var hotspot) == false || hotspot.HasHotspot == false)
			{
				Profiler.BeginSample("MarkForAddition");

				InternalTryAddHotspot(localPosition, exposeTemperature);

				Profiler.EndSample();

				//Return here as InternalTryAddHotspot only adds it to the queue for new hotspots
				//So hotspot wont be available for next section yet
				return;
			}

			//If we are already a hotspot try to increase temperature if allowed to
			if (changeTemp && hotspot.GasMixLocal.Temperature < exposeTemperature)
			{
				hotspot.GasMixLocal.SetTemperature(exposeTemperature);
			}

			//Only do expose if allowed, prevents thread errors when being called off of main thread
			if(doExposure == false) return;

			ExposeHotspotTiles(localPosition, hotspot);
		}

		private void ExposeHotspotTiles(Vector3Int localPosition, MetaDataNode hotspot)
		{
			Vector3Int hotspotWorldPosition;
			try
			{
				hotspotWorldPosition = MatrixManager.LocalToWorldInt(localPosition, matrix.MatrixInfo);
			}
			catch (Exception e)
			{
				Loggy.Error(e.ToString());
				return;
			}

			Expose(localPosition, localPosition, hotspot, hotspotWorldPosition);

			//Expose impassable things on the adjacent tiles too
			Expose(localPosition, localPosition + Vector3Int.right, hotspot, hotspotWorldPosition);
			Expose(localPosition, localPosition + Vector3Int.left, hotspot, hotspotWorldPosition);
			Expose(localPosition, localPosition + Vector3Int.up, hotspot, hotspotWorldPosition);
			Expose(localPosition, localPosition + Vector3Int.down, hotspot, hotspotWorldPosition);
		}

		private void InternalTryAddHotspot(Vector3Int localPosition, float exposeTemperature = -1f)
		{
			MetaDataNode node = metaDataLayer.Get(localPosition, false);
			if(node.Exists == false) return;
			QueueIgnition(node, exposeTemperature);
		}

		private void QueueIgnition(MetaDataNode node, float exposeTemperature)
		{
			if (exposeTemperature < 0) exposeTemperature = node.GasMixLocal.Temperature;
			if (!IsAllowedHotSpot(node, exposeTemperature)) return;

			// Allocate the hotspot only if this request wins the tile in UpdateMe.
			lock (hotspotQueueLock)
			{
				hotspotsToAdd.Add((node, exposeTemperature));
			}
		}

		public bool IsAllowedHotSpot(MetaDataNode node, float exposeTemperature = -1f)
		{
			//Only need to check stuff which has nodes as we are checking gas contents afterwards
			if(node == null) return false;

			GasMix gasMix = node.GasMixLocal;

			if (exposeTemperature < 0)
			{
				exposeTemperature = gasMix.Temperature;
			}

			//Minimum temperature requirement
			if(exposeTemperature < AtmosDefines.FIRE_MINIMUM_TEMPERATURE_TO_EXIST) return false;

			//Minimum oxygen requirement
			if(gasMix.GetMoles(Gas.Oxygen) < 0.5f) return false;
			if(gasMix.GetMoles(Gas.HyperNoblium) >= AtmosDefines.REACTION_OPPRESSION_THRESHOLD) return false;

			if (!GasReactions.HasHotspotFuel(gasMix)) return false;

			//Too much water vapor to sustain a hotspot
			if (gasMix.GasRatio(Gas.WaterVapor) >= MINIMUM_AMOUNT_OF_DAMPNESS_IN_THE_AIR)
			{
				return false;
			}

			//Passed all checks, this position is allowed a hotspot
			return true;
		}

		private void Expose(Vector3Int hotspotPosition, Vector3Int atLocalPosition, MetaDataNode hotspot,
			Vector3Int hotspotWorldPosition)
		{
			bool isSideExposure = hotspotPosition != atLocalPosition;
			Profiler.BeginSample(isSideExposure ? "SideExposure" : "DirectExposure");
			try
			{
				var atWorldPosition = hotspotWorldPosition;
				if (isSideExposure)
				{
					// Burning tiles get their own direct exposure. Flames only brush occupied neighbours.
					if (hotspots.ContainsKey(atLocalPosition) || !metaDataLayer.Get(atLocalPosition).IsOccupied) return;
					atWorldPosition = MatrixManager.LocalToWorldInt(atLocalPosition, matrix.MatrixInfo);
				}

				applyExposure.FireExposure.Update(hotspot, hotspotWorldPosition, atLocalPosition, atWorldPosition);
				matrix.ServerObjects.InvokeOnObjects(applyExposure, atLocalPosition);

				foreach (var tilemapDamage in tilemapDamages)
				{
					tilemapDamage.OnExposed(applyExposure.FireExposure);
				}
			}
			catch (Exception e)
			{
				Loggy.Error(e.ToString());
			}
			finally
			{
				Profiler.EndSample();
			}
		}

		public void AddWindEvent(MetaDataNode node, Vector2Int windDirection, float pressureDifference)
		{
			if (node != MetaDataNode.None && pressureDifference > AtmosConstants.MinWindForce
										  && windDirection != Vector2Int.zero)
			{
				lock (winds)
				{
					// Only active winds have a non-zero direction. Update both under the same lock.
					if (!node.HasWind) winds.Add(node);
					node.WindForce = node.WindForce * ((RollingAverageN - 1) / RollingAverageN) +
					                 (pressureDifference * PushMultiplier) / RollingAverageN;
					node.WindDirection = windDirection;
				}
			}
		}

		/// <summary>
		/// So we can avoid GC caused by creating lambdas, we create one instance of this and re-use it when
		/// applying a fire exposure to multiple objects
		/// </summary>
		private sealed class ApplyExposure : IRegisterTileAction
		{
			public readonly FireExposure FireExposure = new FireExposure();

			public void Invoke(RegisterTile registerTile)
			{
				registerTile.OnExposed(FireExposure);
			}
		}
	}
}
