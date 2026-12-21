using UnityEngine;
using US13.Core.Input_System.InteractionV2.Interactions;
using US13.Items.Food;

namespace US13.Systems.GameModes
{
	public sealed class RestaurantFoodReceiver : MonoBehaviour, IFoodReceiver
	{
		public bool TryReceiveFood(HandApply interaction) =>
			RestaurantManager.Current != null && RestaurantManager.Current.Serve(interaction);
	}
}
