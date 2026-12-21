using System.Text;
using Cysharp.Threading.Tasks;
using UnityEngine;
using US13.Core.Input_System.InteractionV2;
using US13.Core.Input_System.InteractionV2.Interactions;
using US13.Core.Input_System.InteractionV2.Interfaces;
using US13.Items.Traits;
using US13.Systems.NtOS.Core;

namespace US13.Systems.GameModes
{
	[System.Serializable]
	public sealed class RestaurantWelcome : INtOSModule
	{
		public string CommandName { get; set; } = string.Empty;
		public string HelpDoc(NtOS_Device callingDevice) =>
			"<b>ORBITAL DINER</b>    NtOS\n\ndiner help       Office guide\ndiner menu    Set prices\ndiner open     Start service\ndiner orders   Track guests";

		public UniTask Execute(int id, string[] args, NtOS_Device callingDevice, StringBuilder output)
		{
			output.AppendLine(HelpDoc(callingDevice));
			return UniTask.CompletedTask;
		}
	}

	public sealed class RestaurantOffice : MonoBehaviour, INtOSModule, ICheckedInteractable<HandApply>
	{
		[SerializeField] private ItemTrait spaceCash;

		public string CommandName { get; set; } = "diner";
		public string HelpDoc(NtOS_Device callingDevice) => "diner help - manage service, menu prices and deliveries.";

		public UniTask Execute(int id, string[] args, NtOS_Device callingDevice, StringBuilder output)
		{
			var restaurant = RestaurantManager.Current;
			if (restaurant == null || callingDevice.gameObject != gameObject || !restaurant.IsRegister(gameObject))
			{
				output.AppendLine("Office offline.");
				return UniTask.CompletedTask;
			}
			callingDevice.ServerClearHistory();
			output.AppendLine(restaurant.Command(callingDevice.CommandPlayer, string.Join(" ", args)));
			return UniTask.CompletedTask;
		}

		public bool WillInteract(HandApply interaction, NetworkSide side) =>
			interaction.HandObject != null && Validations.HasItemTrait(interaction.HandObject, spaceCash) &&
			DefaultWillInteract.Default(interaction, side, AllowTelekinesis: false);

		public void ServerPerformInteraction(HandApply interaction)
		{
			var restaurant = RestaurantManager.Current;
			if (restaurant != null && restaurant.IsRegister(gameObject)) restaurant.Deposit(interaction);
		}
	}
}
