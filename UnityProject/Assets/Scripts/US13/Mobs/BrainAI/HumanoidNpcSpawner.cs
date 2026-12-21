using Unity.Behavior;
using UnityEngine;
using US13.Core.Lifecycle;
using US13.Systems.Lobby;
using US13.UI.Systems.Character;

namespace US13.Mobs.BrainAI
{
	[DisallowMultipleComponent, RequireComponent(typeof(PlayerBlueprint))]
	public sealed class HumanoidNpcSpawner : MonoBehaviour, IBlueprintSpawnHandler
	{
		[Tooltip("Overrides the species brain graph for this NPC only.")]
		public BehaviorGraph Graph;
		public bool RunWithoutPlayers;

		public void OnBlueprintSpawned(GameObject body)
		{
			if (!body.TryGetComponent<HumanoidNpc>(out var npc)) npc = body.AddComponent<HumanoidNpc>();
			npc.Initialize(Graph, RunWithoutPlayers);
		}

		// Configure the instance before its server spawn hook. Never mutate a shared prefab.
		public static HumanoidNpc SpawnAt(GameObject prefab, Vector3 position, CharacterSheet sheet,
			BehaviorGraph graph = null, bool? runWithoutPlayers = null)
		{
			if (prefab == null || !prefab.TryGetComponent<HumanoidNpcSpawner>(out _) ||
				!prefab.TryGetComponent<PlayerBlueprint>(out _))
			{
				Logs.Loggy.Error($"Cannot spawn {sheet?.Name} at {position}. Expected a player blueprint with a humanoid spawner, got {prefab}.");
				return null;
			}
			var marker = Spawn.ServerPrefab(prefab, position, AutoOnSpawnServerHook: false);
			if (!marker.Successful)
			{
				Logs.Loggy.Error($"Failed to instantiate {prefab.name} at {position} for {sheet?.Name}.");
				return null;
			}
			try
			{
				var spawner = marker.GameObject.GetComponent<HumanoidNpcSpawner>();
				var blueprint = spawner.GetComponent<PlayerBlueprint>();
				var original = spawner.Graph;
				var unattended = spawner.RunWithoutPlayers;
				var originalSheet = blueprint.CharacterSheet;
				try
				{
					spawner.Graph = graph != null ? graph : original;
					spawner.RunWithoutPlayers = runWithoutPlayers ?? unattended;
					blueprint.CharacterSheet = sheet ?? originalSheet;
					Spawn._ServerFireClientServerSpawnHooks(marker);
					var body = blueprint.spawnedObject;
					if (body != null && body.TryGetComponent<HumanoidNpc>(out var npc)) return npc;
					Logs.Loggy.Error($"{prefab.name} did not initialize an NPC for {sheet?.Name} ({sheet?.Species}) at {position}.");
					if (body != null) _ = Despawn.ServerSingle(body);
					return null;
				}
				finally
				{
					spawner.Graph = original;
					spawner.RunWithoutPlayers = unattended;
					blueprint.CharacterSheet = originalSheet;
				}
			}
			finally { _ = Despawn.ServerSingle(marker.GameObject); }
		}
	}
}
