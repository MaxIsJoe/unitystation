using UnityEngine;
using US13.Core.Lighting_System;
using US13.Core.Transform;
using US13.Managers.MatrixManager;
using US13.Managers.NetworkManagement;
using US13.Player;
using US13.PlayerPrefs;
using US13.Shuttles;
using US13.Tilemaps.Behaviours.Layers;

namespace US13.UI.Core
{
	public class ShuttleCameraRenderer : MonoBehaviour
	{
		public Camera renderCamera; // Assign the camera to render
		public RenderTexture renderTexture; // Assign the Render Texture
		public Material materialRadarGreen;

		public static Texture2D Intermediatetexture;
		public static Texture2D texture;
		public static Sprite UISprite;

		public static ShuttleCameraRenderer instance;

		public LightingSystem LightingSystem;

		private Vector3 MatrixCashedPosition;
		private Material matrixOutlineMaterial;

		public static bool RotateCamera = true;

		void Start()
		{

			instance = this;
			// Set the Render Texture to the camera
			renderCamera.targetTexture = renderTexture;
			// Force the camera to render into the Render Texture
			renderCamera.Render();

			// Make sure the RenderTexture is active
			RenderTexture.active = renderTexture;

			// Create a new Texture2D and read the pixels from the RenderTexture
			texture = new Texture2D(renderTexture.width, renderTexture.height);
			Intermediatetexture = new Texture2D(renderTexture.width, renderTexture.height);
			materialRadarGreen.SetTexture("_SecondTex", texture);
			// Create a new Texture2D and read the pixels from the RenderTexture
			texture.ReadPixels(new Rect(0, 0, renderTexture.width, renderTexture.height), 0, 0);
			texture.Apply();

			// Set the texture directly on the Image component
			UISprite = Sprite.Create(
				texture: texture,
				rect: new Rect(0, 0, renderTexture.width, renderTexture.height),
				pivot: new Vector2(0.5f, 0.5f)
			);
			RenderTexture.active  = null;


			if (SecureStuff.PlayerPreferences.HasKey(PlayerPrefKeys.ShuttleRadarRotation) == false)
			{
				SecureStuff.PlayerPreferences.SetString(PlayerPrefKeys.ShuttleRadarRotation, true.ToString());
			}
			RotateCamera = bool.Parse(SecureStuff.PlayerPreferences.GetString(PlayerPrefKeys.ShuttleRadarRotation));
		}

		public void Update()
		{
			if (CustomNetworkManager.IsHeadless) return;

			if (PlayerManager.LocalPlayerObject != null)
			{
				var MatrixMove = PlayerManager.LocalPlayerObject.GetComponentInParent<MatrixMove>();
				if (MatrixMove != null)
				{
					if (MatrixMove.NetworkedMatrixMove.TargetOrientation != OrientationEnum.Default
					    || MatrixMove.NetworkedMatrixMove.SynchronisedVelocity.magnitude > 0
					    || MatrixMove.NetworkedMatrixMove.SynchronisedSpin > 0
					    || MatrixCashedPosition != MatrixMove.NetworkedMatrixMove.SynchronisedPosition)
					{
						LightingSystem.matrixRotationMode = true;
					}
					else
					{
						LightingSystem.matrixRotationMode = false;
					}

					MatrixCashedPosition = MatrixMove.NetworkedMatrixMove.SynchronisedPosition;
				}
			}
		}

		public void UpdateME()
		{
			if (CustomNetworkManager.IsHeadless) return;

			if (PlayerManager.LocalPlayerObject != null)
			{
				if (RotateCamera)
				{
					var MatrixMove = PlayerManager.LocalPlayerObject.GetComponentInParent<MatrixMove>();
					if (MatrixMove != null)
					{
						float angleInRadians = Mathf.Atan2(MatrixMove.NetworkedMatrixMove.ForwardsDirection.y, MatrixMove.NetworkedMatrixMove.ForwardsDirection.x);
						float angleInDegrees = angleInRadians * Mathf.Rad2Deg; ;
						renderCamera.transform.localRotation = Quaternion.Euler(new Vector3(0,0, angleInDegrees-90));
					}
				}
				else
				{
					renderCamera.transform.localRotation = Quaternion.Euler(new Vector3(0,0, 0));
				}
			}

			// Set the Render Texture to the camera
			renderCamera.targetTexture = renderTexture;
			// Force the camera to render into the Render Texture
			renderCamera.Render();

			// Make sure the RenderTexture is active
			RenderTexture.active = renderTexture;
			materialRadarGreen.SetTexture("_SecondTex", texture);
			DrawMatrixOutlines();
			// Create a new Texture2D and read the pixels from the RenderTexture
			Intermediatetexture.ReadPixels(new Rect(0, 0, renderTexture.width, renderTexture.height), 0, 0);
			Intermediatetexture.Apply();

			Graphics.Blit(Intermediatetexture, renderTexture, materialRadarGreen);

			// Create a new Texture2D and read the pixels from the RenderTexture
			texture.ReadPixels(new Rect(0, 0, renderTexture.width, renderTexture.height), 0, 0);
			texture.Apply();

			RenderTexture.active = null;
		}

		private void DrawMatrixOutlines()
		{
			if (MatrixManager.Instance == null) return;
			var player = PlayerManager.LocalPlayerObject;
			var currentMatrix = player != null ? player.GetComponentInParent<Matrix>() : null;
			foreach (var info in MatrixManager.Instance.ActiveMatricesList)
			{
				if (info.Matrix == null) continue;
				var map = info.Matrix.MetaTileMap;
				if (map.BubblingBounds is not BoundsInt bounds || info.Matrix == currentMatrix) continue;
				if (matrixOutlineMaterial == null)
				{
					var shader = Shader.Find("Hidden/Internal-Colored");
					if (shader == null) return;
					matrixOutlineMaterial = new Material(shader);
					matrixOutlineMaterial.SetInt("_ZTest", (int)UnityEngine.Rendering.CompareFunction.Always);
					matrixOutlineMaterial.SetInt("_ZWrite", 0);
				}
				if (!matrixOutlineMaterial.SetPass(0)) return;
				GL.PushMatrix();
				GL.LoadOrtho();
				GL.Begin(GL.LINES);
				GL.Color(Color.white);
				var bottomLeft = new Vector3Int(bounds.xMin, bounds.yMin, 0);
				var bottomRight = new Vector3Int(bounds.xMax, bounds.yMin, 0);
				var topRight = new Vector3Int(bounds.xMax, bounds.yMax, 0);
				var topLeft = new Vector3Int(bounds.xMin, bounds.yMax, 0);
				DrawOutlineEdge(bottomLeft, bottomRight);
				DrawOutlineEdge(bottomRight, topRight);
				DrawOutlineEdge(topRight, topLeft);
				DrawOutlineEdge(topLeft, bottomLeft);
				GL.End();
				GL.PopMatrix();

				void DrawOutlineEdge(Vector3Int from, Vector3Int to)
				{
					var start = renderCamera.WorldToViewportPoint(map.CellToWorld(from));
					var end = renderCamera.WorldToViewportPoint(map.CellToWorld(to));
					GL.Vertex3(start.x, start.y, 0);
					GL.Vertex3(end.x, end.y, 0);
				}
			}
		}

		private void OnDestroy()
		{
			if (matrixOutlineMaterial != null) Destroy(matrixOutlineMaterial);
		}
	}
}
