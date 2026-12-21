using System;
using US13.Systems.Lobby;
using UnityEngine;
using US13.Core.Chat;
using US13.Systems.Occupations;

namespace US13.Systems.GameModes
{
	[CreateAssetMenu(menuName = "ScriptableObjects/GameModes/Space Restaurant")]
	public sealed class SpaceRestaurant : Extended
	{
		public GameObject PassengerBlueprint;
		public Unity.Behavior.BehaviorGraph VisitGraph;
		[Tooltip("Optional passenger character sheets. Each entry is equally likely. Leave empty to use the blueprint's character.")]
		public CharacterSheet[] PassengerProfiles = Array.Empty<CharacterSheet>();
		public Occupation Crew;
		public override bool NonStandardGameplay => true;
		public override Occupation SharedCrewJob => Crew;
		public override string FixedMainStation => MainStations.MainStations[0];
		public RestaurantDish[] Dishes;
		public Supply[] Supplies;
		public RestaurantRules Rules = new();
		private RestaurantManager manager;

		[Serializable]
		public class Supply
		{
			public string Prefab;
			[Min(1)] public int Cost;
			[Min(1)] public int Count = 1;
		}

		public override void SetupRound()
		{
			base.SetupRound();
			manager = new GameObject("Restaurant service").AddComponent<RestaurantManager>();
			manager.Initialize(this);
		}

		public override void StartRound()
		{
			base.StartRound();
			manager.Begin();
		}

		public override void EndRoundReport()
		{
			if (manager != null)
			{
				Chat.AddGameWideSystemMsgToChat(manager.Report());
				manager.Shutdown();
				Destroy(manager.gameObject);
			}
			base.EndRoundReport();
		}
	}
}
