using System.Linq;
using Unity.Behavior;
using UnityEngine;
using US13.Core.Chat;
using US13.Core.Lifecycle;
using US13.Core.Physics;
using US13.HealthV2.Living;
using US13.Objects.Furniture;
using US13.Player;
using US13.Systems.Inventory;
using Util;

namespace US13.Mobs.BrainAI
{
	// Server-side capabilities shared by humanoid activities. A species with an AI organ
	// keeps its normal brain scheduler. Ordinary player species run body actions directly.
	[DisallowMultipleComponent]
	public sealed class HumanoidNpc : MonoBehaviour, IMobIdleBehavior
	{
		public PlayerScript Actor { get; private set; }
		/// <summary>Supply only the role interfaces consumed by the selected graph.</summary>
		public object Activity { get; set; }
		public Vector3Int Local => Actor.RegisterPlayer.LocalPositionServer;
		public bool PlayerControlled => Actor.Mind != null && Actor.Mind.IsActivelyControlling(gameObject);
		private BrainMobAI brain;
		private BehaviorGraphAgent agent;
		private BehaviorGraph graph;
		private bool running, runWithoutPlayers;
		internal BrainMobState CurrentAction { get; set; }
		private BrainMobState walkOwner;
		private Vector3Int? target;
		private double nextMove;

		internal void Initialize(BehaviorGraph selection, bool unattended)
		{
			Actor = GetComponent<PlayerScript>();
			brain = Actor.playerHealth.brain?.GetBodyPartBehavior<BrainMobAI>();
			runWithoutPlayers = unattended;
			if (brain != null) brain.RunWithoutPlayers = unattended;
			SetGraph(selection != null ? selection : brain?.Graph);
		}

		public void SetGraph(BehaviorGraph selection)
		{
			if (target.HasValue) StopWalking();
			if (brain != null)
			{
				brain.Graph = selection;
				return;
			}
			if (graph == selection) return;
			StopGraph();
			graph = selection;
			if (agent == null)
			{
				agent = gameObject.AddComponent<BehaviorGraphAgent>();
				agent.enabled = false;
			}
			MobGraphRuntime.Assign(agent, graph);
		}

		private void Update()
		{
			if (agent == null || agent.Graph == null) return;
			if (Actor.playerHealth.IsDead || PlayerControlled || !Actor.playerMove.IsVisible ||
				(!runWithoutPlayers && !(Actor.RegisterPlayer.Matrix?.PresentPlayers?.Count > 0)))
			{
				StopGraph();
				return;
			}
			if (!running)
			{
				running = true;
				agent.Graph.Start();
			}
			agent.Graph.Tick();
		}

		private void OnDisable() => StopGraph();

		private void OnDestroy()
		{
			if (agent == null) return;
			MobGraphRuntime.Assign(agent, null);
			Destroy(agent);
		}

		private void StopGraph()
		{
			if (!running) return;
			running = false;
			if (agent != null) agent.Graph?.End();
		}

		internal void CancelWalk(BrainMobState owner)
		{
			if (walkOwner == owner) StopWalking();
		}

		public void StopWalking()
		{
			if (brain?.Context != null) brain.Context.ReleaseMovement(this);
			else if (Actor != null && Actor.Traversal != null) Actor.Traversal.CancelCurrentTraversalImmediately();
			walkOwner = null;
			target = null;
		}

		public bool Walk(Vector3Int destination)
		{
			if (Actor.playerHealth.IsCrit || Actor.playerHealth.IsDead || PlayerControlled) return false;
			if (walkOwner != null && walkOwner != CurrentAction) return false;
			if (target != destination)
			{
				if (target.HasValue) StopWalking();
				if (brain?.Context != null && !brain.Context.TryAcquireMovement(this)) return false;
				walkOwner = CurrentAction;
				target = destination;
			}
			if (Actor.playerMove.IsMoving) return false;
			if (Local == destination)
			{
				StopWalking();
				return true;
			}
			if (Time.timeAsDouble < nextMove || Actor.Traversal.IsTraversing) return false;
			nextMove = Time.timeAsDouble + 0.35;
			if ((Local - destination).sqrMagnitude == 1) Actor.Traversal.Move(destination);
			else Actor.Traversal.QueueMovementGoal(destination, strategies: brain?.Settings.TraversalStrategies, cancelOnSlip: true);
			return false;
		}

		float IMobIdleBehavior.WanderInterval => 1.5f;

		bool IMobIdleBehavior.TryWander(Vector2Int direction)
		{
			if (Actor == null || Actor.Traversal == null || Actor.Traversal.IsTraversing ||
				Actor.playerMove.IsMoving || Actor.playerMove.IsBuckled || PlayerControlled ||
				Actor.playerHealth.IsCrit || Actor.playerHealth.IsDead) return false;
			return Actor.Traversal.Move(Local + (Vector3Int)direction).Item1;
		}

		public void Say(string text) => Chat.AddLocalMsgToChat($"{Actor.playerName} says, \"{text}\"", gameObject);

		public void Equip(NamedSlot slot, string prefab)
		{
			var empty = Actor.DynamicItemStorage.GetNamedItemSlots(slot).FirstOrDefault(s => s.IsEmpty);
			if (empty == null) return;
			var item = Spawn.GetPrefabByName(prefab);
			if (item != null) US13.Systems.Inventory.Inventory.ServerSpawnPrefab(item, empty);
		}

		public bool SittingOn(BuckleInteract chair) => chair != null && Actor.playerMove.IsBuckled &&
			Actor.playerMove.BuckledToObject == chair.GetComponent<UniversalObjectPhysics>();

		public void Stand(BuckleInteract chair)
		{
			if (SittingOn(chair)) chair.TryUnbuckle(Actor);
		}

		public bool Sit(Vector3Int cell, System.Func<Vector3Int, BuckleInteract> findChair, ref BuckleInteract chair)
		{
			if (Actor.playerMove.IsBuckled)
			{
				if (Local != cell) Stand(chair);
				return Local == cell && SittingOn(chair);
			}
			if (!Walk(cell)) return false;
			chair = findChair(cell);
			if (chair != null) chair.BucklePlayer(Actor);
			return SittingOn(chair);
		}
	}
}
