using System;
using Unity.Behavior;
using Unity.Properties;
using US13.Systems.GameModes;

namespace US13.Mobs.BrainAI.Actions
{
	[Serializable, GeneratePropertyBag, NodeDescription(name: "Visit Restaurant", story: "Follow restaurant itinerary",
		category: "Mob/Movement", id: "ad1dc1c1a2b34c5d80000000000000ee")]
	public partial class RestaurantVisitAction : BrainMobState
	{
		private RestaurantVisitor visitor;

		protected override Status OnStart()
		{
			if (!CanAct) return Status.Failure;
			var body = AI.Body.gameObject;
			visitor = RestaurantManager.Current?.Visitors.Find(v => v.Body == body);
			return visitor == null ? Status.Failure : Status.Running;
		}

		protected override Status OnUpdate()
		{
			if (!CanAct || visitor.Body == null) return Status.Failure;
			visitor.Navigate();
			return Status.Running;
		}
	}
}
