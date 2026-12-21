using System;
using Unity.Behavior;
using Unity.Properties;
using UnityEngine;
using US13.Systems.Inventory;

namespace US13.Mobs.BrainAI.Actions
{
	// Activities supply world state and business rules. Optional roles can share a sequence.
	public interface IShuttlePassenger
	{
		bool Arriving { get; }
		bool Returning { get; }
		bool Boarding { get; }
		bool CanCross { get; }
		bool Ashore { get; }
		bool OnBoard { get; }
		Vector3Int Ramp { get; }
		Vector3Int Outward { get; }
		Vector3Int Entry { get; }
		Vector3Int Gate { get; }
		Vector3Int ShuttleSeat { get; }
		void Arrived();
		void Boarded();
		void FinishTrip();
	}

	public interface IServiceCounter
	{
		Vector3Int[] Line { get; }
		bool CounterOpen { get; }
	}

	public interface IQueuedCustomer : IServiceCounter
	{
		bool Queuing { get; }
		void JoinQueue();
		int QueueIndex { get; }
		bool RequestService();
	}

	public interface ITicketCustomer : IServiceCounter
	{
		bool WaitingForTicket { get; }
		void PresentTicket();
		void CheckTicket();
		void CounterClosed();
	}

	public interface ISeatedCustomer
	{
		bool Dining { get; }
		bool TakeSeat();
		void CheckMeal();
	}

	public interface ICargoCourier
	{
		bool Delivering { get; }
		Vector3Int ReceivingCell { get; }
		void DropOff();
	}

	[Serializable]
	public abstract class HumanoidAction : BrainMobState
	{
		[NonSerialized] private HumanoidNpc npc;
		[NonSerialized] private double nextCheck;

		protected override Status OnStart()
		{
			// Self is the brain organ on AI species and the player body on other humanoids.
			npc = GameObject.GetComponent<HumanoidNpc>();
			if (npc == null) npc = AI?.Body?.GetComponent<HumanoidNpc>();
			nextCheck = 0;
			return OnUpdate();
		}

		protected override Status OnUpdate()
		{
			if (npc == null || npc.PlayerControlled || npc.Actor.playerHealth.IsDead)
				return Status.Failure;
			if (npc.Actor.playerHealth.IsCrit || Time.timeAsDouble < nextCheck) return Status.Running;
			nextCheck = Time.timeAsDouble + 0.25;
			var actor = npc;
			actor.CurrentAction = this;
			try { return Step(actor) ? Status.Success : Status.Running; }
			finally { actor.CurrentAction = null; }
		}

		protected override void OnEnd()
		{
			if (npc != null) npc.CancelWalk(this);
			npc = null;
		}

		protected abstract bool Step(HumanoidNpc npc);
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Walk To Local Cell", story: "Walk to local cell [X] [Y]",
		category: "Mob/Humanoid", id: "b588763ffed54bac8200000000000030")]
	public partial class WalkToLocalCell : HumanoidAction
	{
		[SerializeReference] public BlackboardVariable<int> X = new();
		[SerializeReference] public BlackboardVariable<int> Y = new();

		protected override bool Step(HumanoidNpc npc) => npc.Walk(new Vector3Int(X.Value, Y.Value, 0));
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Speak Locally", story: "Say [Message] nearby",
		category: "Mob/Humanoid", id: "b588763ffed54bac8200000000000031")]
	public partial class SpeakLocally : HumanoidAction
	{
		[SerializeReference] public BlackboardVariable<string> Message = new();

		protected override bool Step(HumanoidNpc npc)
		{
			if (!string.IsNullOrWhiteSpace(Message.Value)) npc.Say(Message.Value);
			return true;
		}
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Equip Uniform", story: "Equip uniform [Prefab]",
		category: "Mob/Humanoid", id: "b588763ffed54bac8200000000000032")]
	public partial class EquipUniform : HumanoidAction
	{
		[SerializeReference] public BlackboardVariable<string> Prefab = new();

		protected override bool Step(HumanoidNpc npc)
		{
			if (!string.IsNullOrWhiteSpace(Prefab.Value)) npc.Equip(NamedSlot.uniform, Prefab.Value);
			return true;
		}
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Disembark Shuttle", story: "Disembark Shuttle",
		category: "Mob/Humanoid", id: "b588763ffed54bac8200000000000020")]
	public partial class DisembarkShuttle : HumanoidAction
	{
		protected override bool Step(HumanoidNpc npc)
		{
			if (npc.Activity is not IShuttlePassenger trip || !trip.Arriving) return true;
			if (!trip.CanCross) return false;
			if (!trip.Ashore)
			{
				if (trip.OnBoard) npc.Walk(npc.Local == trip.Ramp ? trip.Ramp - trip.Outward : trip.Ramp);
				return false;
			}
			if (!npc.Walk(trip.Entry)) return false;
			trip.Arrived();
			return true;
		}
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Join Service Queue", story: "Join Service Queue",
		category: "Mob/Humanoid", id: "b588763ffed54bac8200000000000021")]
	public partial class JoinServiceQueue : HumanoidAction
	{
		protected override bool Step(HumanoidNpc npc)
		{
			if (npc.Activity is IQueuedCustomer customer && customer.Queuing) customer.JoinQueue();
			return true;
		}
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Advance Service Queue", story: "Advance Service Queue",
		category: "Mob/Humanoid", id: "b588763ffed54bac8200000000000022")]
	public partial class AdvanceServiceQueue : HumanoidAction
	{
		protected override bool Step(HumanoidNpc npc)
		{
			if (npc.Activity is not IQueuedCustomer customer || !customer.Queuing) return true;
			var place = customer.QueueIndex;
			return place >= 0 && place < customer.Line.Length && npc.Walk(customer.Line[place]) &&
				place == 0 && customer.CounterOpen;
		}
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Request Service", story: "Request Service",
		category: "Mob/Humanoid", id: "b588763ffed54bac8200000000000023")]
	public partial class RequestService : HumanoidAction
	{
		protected override bool Step(HumanoidNpc npc)
		{
			return npc.Activity is not IQueuedCustomer customer || !customer.Queuing || customer.RequestService();
		}
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Present Order Ticket", story: "Present Order Ticket",
		category: "Mob/Humanoid", id: "b588763ffed54bac8200000000000024")]
	public partial class PresentOrderTicket : HumanoidAction
	{
		protected override bool Step(HumanoidNpc npc)
		{
			if (npc.Activity is ITicketCustomer customer && customer.WaitingForTicket) customer.PresentTicket();
			return true;
		}
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Wait For Ticket Pickup", story: "Wait For Ticket Pickup",
		category: "Mob/Humanoid", id: "b588763ffed54bac8200000000000025")]
	public partial class WaitForTicketPickup : HumanoidAction
	{
		protected override bool Step(HumanoidNpc npc)
		{
			if (npc.Activity is not ITicketCustomer customer || !customer.WaitingForTicket) return true;
			if (!customer.CounterOpen) customer.CounterClosed();
			else
			{
				npc.Walk(customer.Line[0]);
				customer.CheckTicket();
			}
			return !customer.WaitingForTicket;
		}
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Take Assigned Seat", story: "Take Assigned Seat",
		category: "Mob/Humanoid", id: "b588763ffed54bac8200000000000026")]
	public partial class TakeAssignedSeat : HumanoidAction
	{
		protected override bool Step(HumanoidNpc npc)
		{
			return npc.Activity is not ISeatedCustomer guest || !guest.Dining || guest.TakeSeat();
		}
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Wait For Meal", story: "Wait For Meal",
		category: "Mob/Humanoid", id: "b588763ffed54bac8200000000000027")]
	public partial class WaitForMeal : HumanoidAction
	{
		protected override bool Step(HumanoidNpc npc)
		{
			if (npc.Activity is not ISeatedCustomer guest || !guest.Dining) return true;
			if (guest.TakeSeat()) guest.CheckMeal();
			return !guest.Dining;
		}
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Reach Delivery Point", story: "Reach Delivery Point",
		category: "Mob/Humanoid", id: "b588763ffed54bac8200000000000028")]
	public partial class ReachDeliveryPoint : HumanoidAction
	{
		protected override bool Step(HumanoidNpc npc)
		{
			return npc.Activity is not ICargoCourier courier || !courier.Delivering || npc.Walk(courier.ReceivingCell);
		}
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Drop Off Cargo", story: "Drop Off Cargo",
		category: "Mob/Humanoid", id: "b588763ffed54bac8200000000000029")]
	public partial class DropOffCargo : HumanoidAction
	{
		protected override bool Step(HumanoidNpc npc)
		{
			if (npc.Activity is ICargoCourier courier && courier.Delivering) courier.DropOff();
			return true;
		}
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Return To Shuttle", story: "Return To Shuttle",
		category: "Mob/Humanoid", id: "b588763ffed54bac820000000000002a")]
	public partial class ReturnToShuttle : HumanoidAction
	{
		protected override bool Step(HumanoidNpc npc)
		{
			if (npc.Activity is not IShuttlePassenger trip || !trip.Returning) return true;
			if (trip.OnBoard)
			{
				trip.Boarded();
				return true;
			}
			if (trip.Ashore && (npc.Local != trip.Gate || trip.CanCross))
				npc.Walk(npc.Local == trip.Gate ? trip.Gate + trip.Outward : trip.Gate);
			return false;
		}
	}

	[Serializable, GeneratePropertyBag, NodeDescription(name: "Reach Shuttle Seat", story: "Reach Shuttle Seat",
		category: "Mob/Humanoid", id: "b588763ffed54bac820000000000002b")]
	public partial class ReachShuttleSeat : HumanoidAction
	{
		protected override bool Step(HumanoidNpc npc)
		{
			if (npc.Activity is not IShuttlePassenger trip || !trip.Boarding) return true;
			if (!trip.OnBoard || !npc.Walk(trip.ShuttleSeat)) return false;
			trip.FinishTrip();
			return true;
		}
	}
}
