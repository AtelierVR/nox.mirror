using Nox.CCK.Utils;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR;

namespace Nox.CCK.Mirror {
	/// <summary>
	/// A high-quality planar mirror for URP with XR (VR/AR) support.
	/// The mirror uses transform.up as the reflection normal.
	/// For a vertical mirror, rotate the object so Y (green arrow) points toward the viewer.
	/// </summary>
	[ExecuteAlways]
	[RequireComponent(typeof(Renderer))]
	public class Mirror : MonoBehaviour {
		[Header("Mirror Settings")]
		[SerializeField, Tooltip("Take the resolution from the mirror settings of the session. Turn it off to keep the resolution of this mirror only (a world creator's choice) - a Personal Mirror ignores the switch and always follows the settings.")]
		private bool _useResolutionSettings = true;

		[Range(MirrorSettings.MinimalResolution, MirrorSettings.MaximalResolution)]
		[SerializeField] private float _resolutionScale = MirrorSettings.Resolution;

		[SerializeField, Tooltip("Take the reflection layers from the mirror settings of the session. Turn it off to keep the layers of this mirror only (a world creator's choice) - a Personal Mirror ignores the switch and always follows the settings.")]
		private bool _useReflectionLayersSettings = true;

		[SerializeField, Tooltip("Longest side of the reflection textures, in pixels.")]
		private int _maxResolution = 2048;

		[SerializeField, Tooltip("Layers the reflection camera renders when the mirror does not take them from the settings.")]
		private LayerMask _reflectionLayers = -1;

		/// <summary>
		/// Scale applied to the screen resolution of the reflection: the one of <see cref="MirrorSettings"/> when
		/// <c>_useResolutionSettings</c> is on, the local value otherwise.
		/// </summary>
		public virtual float ResolutionScale
			=> _useResolutionSettings
				? MirrorSettings.Resolution
				: _resolutionScale;

		/// <summary>
		/// Layers the reflection camera renders: the ones of <see cref="MirrorSettings"/> when
		/// <c>_useReflectionLayersSettings</c> is on, the local mask otherwise.
		/// </summary>
		public virtual LayerMask ReflectionLayers
			=> _useReflectionLayersSettings
				? MirrorSettings.ReflectionLayers
				: _reflectionLayers;

		[Header("Rendering")]
		[SerializeField] private float _clipPlaneOffset = 0.07f;

		// Private fields
		private Camera _mirrorCamera;
		private RenderTexture _reflectionTextureLeft;
		private RenderTexture _reflectionTextureRight;
		private Renderer _renderer;
		private Material _mirrorMaterial;
		private MaterialPropertyBlock _propertyBlock;

		private bool _texturesAssigned;
		private int _lastTextureWidth;
		private int _lastTextureHeight;

		/// <summary>Pose of each eye in the head frame, captured once per source camera (see <see cref="CaptureEyes"/>).</summary>
		private Camera _eyeCaptureCamera;
		private bool _eyesCaptured;
		private Matrix4x4 _eyeLeftLocal;
		private Matrix4x4 _eyeRightLocal;

		private static readonly int LeftEyeTextureId = Shader.PropertyToID("_LeftEyeTexture");
		private static readonly int RightEyeTextureId = Shader.PropertyToID("_RightEyeTexture");

		private static bool s_IsRendering;
		private const string MirrorShaderName = "Nox/MirrorShader";

		/// <summary>
		/// First mirror camera taken out of the XR eyes. The next ones inherit the value from it:
		/// <see cref="Camera.CopyFrom"/> reads <c>stereoTargetEye</c> without logging, where writing that property
		/// under a scriptable render pipeline makes Unity log a warning with a full stack trace on every call.
		/// </summary>
		private static Camera s_EyeMaskSource;

		/// <summary>Whether this mirror already took its camera out of the XR eyes.</summary>
		private bool _eyeMaskApplied;

		/// <summary>Frustum planes of the camera being rendered, reused (CalculateFrustumPlanes allocates).</summary>
		private readonly Plane[] _frustum = new Plane[6];

		/// <summary>Whether this mirror already rendered its reflection during the current frame.</summary>
		private int _renderedFrame = -1;

		/// <summary>
		/// Camera waiting for its reflection to be rendered. The render is submitted outside the render
		/// loop (see <see cref="RenderPending"/>): a nested <c>SubmitRenderRequest</c> issued from inside
		/// another camera's rendering breaks URP's job scheduling (<c>ZBinningJob</c>) and the reflection
		/// probe data.
		/// </summary>
		private Camera _pendingCamera;

		/// <summary>
		/// Forces the settings of the session on this mirror, whatever its own switches say: what the personal
		/// mirror needs, since the sliders of the settings are the only thing that drives it.
		/// </summary>
		/// <param name="resolution">Whether the resolution follows the settings.</param>
		/// <param name="layers">Whether the reflection layers follow the settings.</param>
		public void UseSettings(bool resolution = true, bool layers = true) {
			_useResolutionSettings = resolution;
			_useReflectionLayersSettings = layers;
		}

		protected virtual void OnEnable() {
			_renderer = GetComponent<Renderer>();
			_propertyBlock = new MaterialPropertyBlock();

			EnsureMirrorMaterial();

			RenderOrder.Subscribe(OnBeginCameraRendering, RenderPhase.Capture);

			// After the poses of the frame: the rig writes them in the render loop (see XRFollow), so a mirror drawn
			// from LateUpdate reflects the pose of the previous frame and trails the head by one.
			BeforeRender.Subscribe(RenderPending, BeforeRenderPhase.Draw);

#if UNITY_EDITOR
			// There is no render loop outside the play mode: the Scene view still needs its mirror.
			UnityEditor.EditorApplication.update += RenderPendingInEditor;
#endif
		}

		private void OnDisable() {
			RenderOrder.Unsubscribe(OnBeginCameraRendering);

			BeforeRender.Unsubscribe(RenderPending);

#if UNITY_EDITOR
			UnityEditor.EditorApplication.update -= RenderPendingInEditor;
#endif

			Cleanup();
		}

#if UNITY_EDITOR
		/// <summary>
		/// Feeds the Scene view outside the play mode. In the play mode the editor tick runs before the poses of the
		/// frame are written (see <c>XRFollow</c>): taking the pending camera there drew the reflection from the pose
		/// of the previous frame and left nothing for the BeforeRender pass to draw.
		/// </summary>
		private void RenderPendingInEditor() {
			if (Application.isPlaying)
				return;

			RenderPending();
		}
#endif

		private void EnsureMirrorMaterial() {
			if (_renderer == null)
				return;

			var currentMat = _renderer.sharedMaterial;
			if (currentMat != null && currentMat.shader != null &&
				currentMat.shader.name == MirrorShaderName)
				return;

			var shader = Shader.Find(MirrorShaderName);
			if (shader == null) {
				Debug.LogError($"[Mirror] Shader '{MirrorShaderName}' not found!");
				return;
			}

			_mirrorMaterial = new Material(shader) {
				name = "Mirror Material",
				hideFlags = HideFlags.DontSave
			};

			_renderer.sharedMaterial = _mirrorMaterial;
		}

		private void EnsureMirrorCamera() {
			if (_mirrorCamera != null)
				return;

			var go = new GameObject("Mirror Camera", typeof(Camera));
			go.hideFlags = HideFlags.HideAndDontSave;

			_mirrorCamera = go.GetComponent<Camera>();
			_mirrorCamera.enabled = false;
			_eyeMaskApplied = false;

			// Add URP camera data
			var urpData = go.AddComponent<UniversalAdditionalCameraData>();
			urpData.renderShadows = false;
			urpData.requiresColorOption = CameraOverrideOption.Off;
			urpData.requiresDepthOption = CameraOverrideOption.Off;
			urpData.renderPostProcessing = false;
			urpData.volumeLayerMask = 0;
		}

		private void EnsureRenderTextures(Camera cam) {
			int sourceWidth, sourceHeight;
			if (cam.stereoEnabled) {
				var eyeDesc = XRSettings.eyeTextureDesc;
				sourceWidth = eyeDesc.width > 0 ? eyeDesc.width : cam.pixelWidth;
				sourceHeight = eyeDesc.height > 0 ? eyeDesc.height : cam.pixelHeight;
			} else {
				sourceWidth = cam.pixelWidth;
				sourceHeight = cam.pixelHeight;
			}

			// ResolutionScale has to stay in this ceiling: in stereo the reflection is drawn for two eyes, and a
			// reflection sized without that scale comes out blurry on the resolutions the setting offers.
			var maxSize = cam.stereoEnabled
				? Mathf.Min(_maxResolution, Mathf.RoundToInt(MirrorSettings.StereoMaxResolution * ResolutionScale))
				: _maxResolution;

			var ratio = Mathf.Min(ResolutionScale, maxSize / (float)Mathf.Max(sourceWidth, sourceHeight));

			var w = Mathf.Clamp(Mathf.RoundToInt(sourceWidth * ratio), 64, maxSize);
			var h = Mathf.Clamp(Mathf.RoundToInt(sourceHeight * ratio), 64, maxSize);

			var sizeChanged = _lastTextureWidth != w || _lastTextureHeight != h;

			if (!_reflectionTextureLeft || sizeChanged) {
				if (_reflectionTextureLeft) {
					_reflectionTextureLeft.Release();
					DestroyImmediate(_reflectionTextureLeft);
				}

				_reflectionTextureLeft = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32) {
					name = "Mirror Left",
					hideFlags = HideFlags.DontSave
				};

				_texturesAssigned = false;
				_lastTextureWidth = w;
				_lastTextureHeight = h;
			}

			if (cam.stereoEnabled) {
				if (!_reflectionTextureRight || sizeChanged) {
					if (_reflectionTextureRight) {
						_reflectionTextureRight.Release();
						DestroyImmediate(_reflectionTextureRight);
					}

					_reflectionTextureRight = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32) {
						name = "Mirror Right",
						hideFlags = HideFlags.DontSave
					};

					_texturesAssigned = false;
				}
			}
		}

		private void OnBeginCameraRendering(Camera cam) {
			if (cam.cameraType != CameraType.Game && cam.cameraType != CameraType.SceneView)
				return;

			if (cam.cameraType == CameraType.SceneView) {
#if UNITY_EDITOR
				if (!IsSceneViewVisible(cam))
					return;
#else
				return;
#endif
			}

			if (_mirrorCamera && cam == _mirrorCamera)
				return;

			if (s_IsRendering)
				return;

			// A stereo frame renders one camera per eye, and this mirror renders both eyes itself in a single
			// pass: the callback of the second eye would draw the exact same two textures again.
			if (_renderedFrame == Time.frameCount)
				return;

			if (!enabled || !_renderer || !_renderer.enabled)
				return;

			if (!_renderer.isVisible)
				return;

			GeometryUtility.CalculateFrustumPlanes(cam, _frustum);
			if (!GeometryUtility.TestPlanesAABB(_frustum, _renderer.bounds))
				return;

			_renderedFrame = Time.frameCount;
			_pendingCamera = cam;
		}

#if UNITY_EDITOR
		/// <summary>
		/// Tells whether a scene view camera belongs to a scene view currently on screen. Unity keeps the camera
		/// of a scene view docked behind another tab alive, without ever rendering it: only a scene view that is
		/// displayed needs its reflection, in the play mode as well as outside of it.
		/// </summary>
		private static bool IsSceneViewVisible(Camera cam) {
			foreach (var view in UnityEditor.SceneView.sceneViews) {
				var sceneView = view as UnityEditor.SceneView;

				if (!sceneView || sceneView.camera != cam)
					continue;

				return sceneView.position.width > 0f
					&& sceneView.position.height > 0f
					&& cam.pixelWidth > 0
					&& cam.pixelHeight > 0;
			}

			return false;
		}
#endif

		/// <summary>Renders the reflection requested by the camera callback, once, outside the render loop.</summary>
		private void RenderPending() {
			var cam = _pendingCamera;
			_pendingCamera = null;

			if (!cam || s_IsRendering)
				return;

			s_IsRendering = true;

			try {
				RenderMirror(cam);
			} finally {
				s_IsRendering = false;
			}
		}

		private void RenderMirror(Camera cam) {
			EnsureMirrorCamera();
			EnsureRenderTextures(cam);

			ApplyEyeMask(cam);
			SyncSettings(cam);
			_mirrorCamera.enabled = false;

			if (cam.stereoEnabled && !CaptureEyes(cam))
				return;

			if (cam.stereoEnabled) {
				RenderEye(cam, Camera.StereoscopicEye.Left, _reflectionTextureLeft);
				RenderEye(cam, Camera.StereoscopicEye.Right, _reflectionTextureRight);

				if (!_texturesAssigned) {
					_propertyBlock.SetTexture(LeftEyeTextureId, _reflectionTextureLeft);
					_propertyBlock.SetTexture(RightEyeTextureId, _reflectionTextureRight);
					_renderer.SetPropertyBlock(_propertyBlock);
					_texturesAssigned = true;
				}
			} else {
				RenderEye(cam, Camera.StereoscopicEye.Left, _reflectionTextureLeft);

				if (!_texturesAssigned) {
					_propertyBlock.SetTexture(LeftEyeTextureId, _reflectionTextureLeft);
					_propertyBlock.SetTexture(RightEyeTextureId, _reflectionTextureLeft);
					_renderer.SetPropertyBlock(_propertyBlock);
					_texturesAssigned = true;
				}
			}
		}

		/// <summary>
		/// Takes the mirror camera out of the XR eyes, once, and only when the camera it reflects really renders in
		/// stereo: the value means nothing otherwise and writing it always logs a warning (see
		/// <see cref="s_EyeMaskSource"/>). A mirror submits its own render request, so its camera must never render
		/// into an eye texture.
		/// </summary>
		private void ApplyEyeMask(Camera cam) {
			if (_eyeMaskApplied || !cam.stereoEnabled)
				return;

			_eyeMaskApplied = true;

			if (s_EyeMaskSource && s_EyeMaskSource.stereoTargetEye == StereoTargetEyeMask.None) {
				_mirrorCamera.CopyFrom(s_EyeMaskSource);
				_mirrorCamera.enabled = false;
				return;
			}

			_mirrorCamera.stereoTargetEye = StereoTargetEyeMask.None;
			s_EyeMaskSource = _mirrorCamera;
		}

		/// <summary>
		/// Copies the settings of the source camera the reflection needs. <see cref="Camera.CopyFrom"/> is not used
		/// per frame: it also copies <c>stereoTargetEye</c>, which the mirror has to keep at <c>None</c>, and
		/// writing that property back under a scriptable render pipeline makes Unity log a warning with a full
		/// stack trace on every frame - 8 KB of garbage and ~0.35 ms of a 7 ms frame (profiler capture of
		/// 2026-11-14). The fields below are the ones <c>CopyFrom</c> set that a reflection uses; the rest of the
		/// mirror camera is driven explicitly by <see cref="RenderEye"/>.
		/// </summary>
		private void SyncSettings(Camera cam) {
			_mirrorCamera.cameraType             = cam.cameraType;
			_mirrorCamera.clearFlags             = cam.clearFlags;
			_mirrorCamera.backgroundColor        = cam.backgroundColor;
			_mirrorCamera.cullingMask            = cam.cullingMask;
			_mirrorCamera.nearClipPlane          = cam.nearClipPlane;
			_mirrorCamera.farClipPlane           = cam.farClipPlane;
			_mirrorCamera.fieldOfView            = cam.fieldOfView;
			_mirrorCamera.aspect                 = cam.aspect;
			_mirrorCamera.orthographic           = cam.orthographic;
			_mirrorCamera.orthographicSize       = cam.orthographicSize;
			_mirrorCamera.depth                  = cam.depth;
			_mirrorCamera.rect                   = cam.rect;
			_mirrorCamera.allowHDR               = cam.allowHDR;
			_mirrorCamera.allowMSAA              = cam.allowMSAA;
			_mirrorCamera.allowDynamicResolution = cam.allowDynamicResolution;
		}

		/// <summary>
		/// Layers a reflection draws: the ones of the settings without the ones a reflection never renders
		/// (see <see cref="MirrorSettings.UnreflectedLayers"/>). The UI carries the menus, the nameplates, the hover glow
		/// and the mirror panels themselves: drawn again by every reflection pass, the personal menu alone cost its
		/// 211 graphics per pass (measured: 666 draw calls with the menu open against 150 without).
		/// </summary>
		private int ReflectionLayerMask() {
			var mask = ReflectionLayers.value;

			foreach (var name in MirrorSettings.UnreflectedLayers) {
				var layer = LayerMask.NameToLayer(name);

				if (layer >= 0)
					mask &= ~(1 << layer);
			}

			return mask;
		}

		private static readonly Matrix4x4 FlipZ = Matrix4x4.Scale(new Vector3(1f, 1f, -1f));

		private static Matrix4x4 CameraPose(Transform transform)
			=> Matrix4x4.TRS(transform.position, transform.rotation, Vector3.one);

		/// <summary>
		/// Pose of each eye in the head frame, read once from the stereo view matrices. The two eyes of one snapshot
		/// give their midpoint, so the offset carries none of the pose the runtime latched them with - a reflection
		/// drawn from that pose trails the head by a frame, the head transform being the pose of the frame (see
		/// <c>XRFollow</c>).
		/// </summary>
		private bool CaptureEyes(Camera cam) {
			if (_eyeCaptureCamera == cam && _eyesCaptured)
				return true;

			var left  = cam.GetStereoViewMatrix(Camera.StereoscopicEye.Left);
			var right = cam.GetStereoViewMatrix(Camera.StereoscopicEye.Right);
			if (left.determinant == 0f || right.determinant == 0f)
				return false;

			var leftPose  = left.inverse * FlipZ;
			var rightPose = right.inverse * FlipZ;
			var mid       = ((Vector3)leftPose.GetColumn(3) + (Vector3)rightPose.GetColumn(3)) * 0.5f;

			// The pair is the pose the runtime latched: its midpoint and the rotation the eyes share. Inverting that
			// pose leaves the offset of each eye in the head frame - the rotation has to go with it, a translation
			// alone would keep the world rotation of the eye and compose it twice with the head.
			var latched = Matrix4x4.TRS(mid, leftPose.rotation, Vector3.one);

			_eyeLeftLocal  = latched.inverse * leftPose;
			_eyeRightLocal = latched.inverse * rightPose;
			_eyeCaptureCamera = cam;
			_eyesCaptured     = true;
			return true;
		}

		private void RenderEye(Camera sourceCam, Camera.StereoscopicEye eye, RenderTexture target) {
			var stereo = sourceCam.stereoEnabled;

			// The pose of the frame is the one the head transform carries: the XR runtime hands out its view and eye
			// matrices for the pose of the previous frame. What is taken from the eyes is their offset in the head.
			var head    = CameraPose(sourceCam.transform);
			var eyePose = stereo && _eyesCaptured
				? head * (eye == Camera.StereoscopicEye.Left ? _eyeLeftLocal : _eyeRightLocal)
				: head;
			var eyeView = FlipZ * eyePose.inverse;

			var projMatrix = stereo
				? sourceCam.GetStereoProjectionMatrix(eye)
				: sourceCam.projectionMatrix;

			var mirrorPos = transform.position;
			var mirrorNormal = transform.up;

			var d = -Vector3.Dot(mirrorNormal, mirrorPos) - _clipPlaneOffset;
			var reflectionPlane = new Vector4(mirrorNormal.x, mirrorNormal.y, mirrorNormal.z, d);

			var reflectionMatrix = CalculateReflectionMatrix(reflectionPlane);

			var eyePos = eyeView.inverse.MultiplyPoint(Vector3.zero);
			var reflectedPos = reflectionMatrix.MultiplyPoint(eyePos);

			_mirrorCamera.transform.position = reflectedPos;
			_mirrorCamera.transform.rotation = sourceCam.transform.rotation;
			_mirrorCamera.projectionMatrix = projMatrix;
			_mirrorCamera.worldToCameraMatrix = eyeView * reflectionMatrix;

			var clipPlane = CameraHelper.CameraSpacePlane(
				_mirrorCamera,
				mirrorPos,
				mirrorNormal,
				_clipPlaneOffset,
				1.0f
			);
			_mirrorCamera.projectionMatrix = _mirrorCamera.CalculateObliqueMatrix(clipPlane);

                        _mirrorCamera.cullingMask = ReflectionLayerMask();
			_mirrorCamera.targetTexture = target;

			CameraChop.RestoreAllScales();

			GL.invertCulling = true;
			RenderPipeline.SubmitRenderRequest(_mirrorCamera, new UniversalRenderPipeline.SingleCameraRequest { destination = target });
			GL.invertCulling = false;

			CameraChop.HideAllForCamera(sourceCam);
		}

		private static Matrix4x4 CalculateReflectionMatrix(Vector4 plane) {
			var m = Matrix4x4.identity;

			m.m00 = 1f - 2f * plane[0] * plane[0];
			m.m01 = -2f * plane[0] * plane[1];
			m.m02 = -2f * plane[0] * plane[2];
			m.m03 = -2f * plane[3] * plane[0];

			m.m10 = -2f * plane[1] * plane[0];
			m.m11 = 1f - 2f * plane[1] * plane[1];
			m.m12 = -2f * plane[1] * plane[2];
			m.m13 = -2f * plane[3] * plane[1];

			m.m20 = -2f * plane[2] * plane[0];
			m.m21 = -2f * plane[2] * plane[1];
			m.m22 = 1f - 2f * plane[2] * plane[2];
			m.m23 = -2f * plane[3] * plane[2];

			m.m30 = 0f;
			m.m31 = 0f;
			m.m32 = 0f;
			m.m33 = 1f;

			return m;
		}

		private void Cleanup() {
			if (_mirrorCamera) {
				DestroyImmediate(_mirrorCamera.gameObject);
				_mirrorCamera = null;
			}

			if (_reflectionTextureLeft) {
				_reflectionTextureLeft.Release();
				DestroyImmediate(_reflectionTextureLeft);
				_reflectionTextureLeft = null;
			}

			if (_reflectionTextureRight) {
				_reflectionTextureRight.Release();
				DestroyImmediate(_reflectionTextureRight);
				_reflectionTextureRight = null;
			}
		}

#if UNITY_EDITOR
		private void Reset() {
			_renderer = GetComponent<Renderer>();
			EnsureMirrorMaterial();
		}

		private void OnValidate() {
			_renderer ??= GetComponent<Renderer>();
		}

		private void OnDrawGizmosSelected() {
			Gizmos.color = Color.cyan;
			Gizmos.matrix = transform.localToWorldMatrix;
			Gizmos.DrawWireCube(Vector3.zero, new Vector3(1, 0.01f, 1));

			Gizmos.color = Color.green;
			Gizmos.DrawLine(Vector3.zero, Vector3.up * 0.5f);
			Gizmos.DrawSphere(Vector3.up * 0.5f, 0.02f);
		}
#endif
	}
}
