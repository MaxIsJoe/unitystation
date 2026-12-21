using System;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine.UI;
using US13.Core.Networking.AsyncMessageQueue;
using US13.Managers;
using US13.Managers.SubSceneManager;
using US13.Messages.Client.Admin;
using US13.Messages.Server.JoinedViewer;
using US13.Player;
using US13.Systems.Occupations;
using US13.UI.Systems.IngameMenu;
using US13.UI.Systems.PreRound;

namespace US13.Systems.GameModes
{
	[Serializable]
	public sealed class RestaurantJoin : IJoinUIStructure
	{
		[NonSerialized] private GUI_PreRoundWindow window;
		[NonSerialized] private Button join, character, start;
		[NonSerialized] private bool ready, busy;

		public void Populate(GUI_PreRoundWindow win)
		{
			window = win;
			join = win.ButtonsArea.CreateInteractableButton("Join crew", () => _ = Join());
			character = win.ButtonsArea.CreateInteractableButton("Character", win.OnCharacterButton);
			win.CountdownArea.OnFinishedCountingDown.AddListener(Refresh);
			GameManager.Instance.OnCurrentRoundStateChange += Refresh;
			JobRequestFailedMessage.OnRequestFailed += Rejected;
		}

		private void Rejected(JobRequestError error)
		{
			if (window == null) return;
			ModalPanelManager.Instance.Inform(error switch
			{
				JobRequestError.PositionsFilled => "The restaurant crew is full.",
				JobRequestError.JobBanned => "You cannot join the kitchen crew with a cook job ban.",
				JobRequestError.RoundNotReady => "The shift hasn't started yet.",
				_ => "Unable to join the crew. Please try again."
			});
		}

		private async UniTask Join()
		{
			if (busy) return;
			busy = true;
			Refresh();
			try
			{
				var reply = await RpcMessageQueue.Instance.Queue(RequestHandlerConstants.REQUEST_ROUND_STATUS);
				if (window == null || reply.Status != MessageStatus.Success) return;
				var state = reply.DeserializeFromText<RoundState>();
				GameManager.Instance.CurrentRoundState = state;
				var viewer = PlayerManager.LocalViewerScript;
				if (viewer == null || SubSceneManager.Instance.clientIsLoadingSubscene)
				{
					ModalPanelManager.Instance.Inform("The restaurant is still loading. Please try again shortly.");
					return;
				}
				if (state == RoundState.PreRound)
				{
					ready = !ready;
					viewer.SetReady(ready);
				}
				else if (state == RoundState.Started && !PlayerManager.HasSpawned)
				{
					if (!PlayerList.Instance.ClientJobBanCheck(JobType.COOK))
					{
						ModalPanelManager.Instance.Inform("You cannot join the kitchen crew with a cook job ban.");
						return;
					}
					viewer.RequestJob(JobType.COOK);
					await UniTask.Delay(1500);
				}
			}
			finally
			{
				busy = false;
				Refresh();
			}
		}

		public void Refresh()
		{
			if (window == null || join == null) return;
			var state = GameManager.Instance.CurrentRoundState;
			bool ended = state is RoundState.Ended or RoundState.Restarting;
			if (state == RoundState.Started) ready = false;
			window.ButtonsArea.SetTitle(ended ? "Service ended" : "Space Restaurant");
			join.interactable = !busy && !ended;
			join.GetComponentInChildren<TMP_Text>().text = busy ? "Joining..." : ready ? "Cancel ready" : "Join crew";
			character.interactable = !ready && !busy;
			if (start == null && PlayerList.HasTAGClient(TAG.MANAGE_ROUND_START))
				start = window.ButtonsArea.CreateInteractableButton("[A] Start Now", window.StartNowButton);
			if (start != null) start.gameObject.SetActive(state == RoundState.PreRound);
		}

		public void Cleanup()
		{
			if (window != null) window.CountdownArea.OnFinishedCountingDown.RemoveListener(Refresh);
			GameManager.Instance.OnCurrentRoundStateChange -= Refresh;
			JobRequestFailedMessage.OnRequestFailed -= Rejected;
			window = null;
		}
	}
}
