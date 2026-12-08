using Nox.CCK.Theme;
using Nox.UI.Declarative;
using Nox.UI.Widgets;
using UnityEngine;

namespace Nox.Mirror {
	/// <summary>
	/// Widget of the player menu that takes the personal mirror in front of the player (see
	/// <see cref="PersonalMirrorSpawner"/>).
	/// <para>
	/// The button is greyed out when the session refuses the personal mirror and while a spawned panel
	/// listens to that flag. While a panel is out, the tile keeps the accent colour of a selected item.
	/// </para>
	/// </summary>
	public class MirrorWidget : IWidgetDocument {
		/// <summary>Opacity of the tile while the panel is out: the strength of a selected item.</summary>
		private const float ACTIVE_ALPHA = 0.149f;

		public static string GetDefaultPath()
			=> "personalMirror";

		public static IWidgetGenerator Generator()
			=> new WidgetGenerator(_ => new MirrorWidget());

		private UiNode _root;

		public string Path
			=> GetDefaultPath();

		public Vector2Int Size
			=> Vector2Int.one;

		public int Priority
			=> 95;

		public INode Root {
			get {
				if (_root != null && !_root.IsDirty)
					return _root;

				return _root = Build();
			}
		}

		public void OnEnable() {
			PersonalMirrorSpawner.OnAllowedChanged.AddListener(OnStateChanged);
			PersonalMirrorSpawner.OnSpawnChanged.AddListener(OnStateChanged);
			ThemeManager.OnThemeChanged.AddListener(OnThemeChanged);
		}

		public void OnDisable() {
			PersonalMirrorSpawner.OnAllowedChanged.RemoveListener(OnStateChanged);
			PersonalMirrorSpawner.OnSpawnChanged.RemoveListener(OnStateChanged);
			ThemeManager.OnThemeChanged.RemoveListener(OnThemeChanged);
		}

		public void OnDestroy()
			=> OnDisable();

		private void OnStateChanged(bool _)
			=> Invalidate();

		private void OnThemeChanged(string _)
			=> Invalidate();

		private void Invalidate() {
			if (_root != null)
				_root.IsDirty = true;
		}

		private void OnClick()
			=> PersonalMirrorSpawner.Toggle();

		private UiNode Build()
			=> UiWidgetCard.Action(
				"icons/mirror.png",
				OnClick,
				!PersonalMirrorSpawner.Allowed,
				PersonalMirrorSpawner.IsSpawned
					? Accent()
					: null
			);

		/// <summary>Accent of the theme, at the opacity of a selected item.</summary>
		private static Color Accent() {
			var accent = ThemeManager.Current.Map(ThemeAsset.Accent);
			accent.a = ACTIVE_ALPHA;
			return accent;
		}
	}
}

