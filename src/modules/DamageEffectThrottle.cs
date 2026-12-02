// DamageEffectThrottle: NailOptimization module (api level 3). Replaces the standalone mod Lobotomy.DamageEffectThrottle.
// Harmony 1.0.9.1. No lock / ?. / interpolation. Fail-open in every patch.
// Build: reference NailOptimization.dll, 0Harmony, Assembly-CSharp, UnityEngine. Output goes to <NailOptimization>/modules/.
// The standalone DamageEffectThrottle.dll must be removed from BaseMods (double Prefix otherwise).
//
// 1) Damage popups: Prefix on UnitModel.MakeDamageEffect (the vanilla caller of DamageEffect.Invoker, ignores its result),
//    priority Last so foreign Prefixes run first. DamageEffect.Invoker itself is not patched: a mod that calls it and uses
//    the result always gets a popup. Budget: N per frame and M per second, over budget the popup is not created.
// 2) Blood: ... -> PassageObject.AddBloodMapObject(BloodMapObjectModel model) creates the splash under
//    SefiraMapLayer.instance.bloodNode (always, no early exit; the new object is the last child of bloodNode).
//    - Prefix: when the passage already has >= MaxBloodPerPassage tracked splashes, the oldest one is removed.
//    - Postfix: finds the created object (last children of bloodNode whose model is the argument) and tracks it.
//    - EffectLayer.Update Postfix: every SweepInterval seconds removes splashes older than BloodLifetimeSeconds.
//    bloodNode is destroyed by the game at the end of the day; the tracker only drops its references then.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Harmony;
using UnityEngine;
using N = NailOptimization;

namespace DamageEffectThrottle
{
	// Kept empty: module DLLs ship an empty Harmony_Patch (dnSpy edit target; Add_On does not scan modules/).
	public class Harmony_Patch
	{
	}

	public class DamageModule : N.ModuleBase
	{
		public const string Id = "DamageEffectThrottle";
		public const string HarmonyId = "Lobotomy.NailOptimization.DamageEffectThrottle";

		public override string Name
		{
			get
			{
				return Id;
			}
		}

		public override string Version
		{
			get
			{
				return "1.7";
			}
		}

		// Literal on purpose: a const from Core would be inlined at compile time.
		public override int RequiredApiLevel
		{
			get
			{
				return 3;
			}
		}

		public override void Init()
		{
			DamageState.Bind();
			N.ResetRegistry.Register(new DamageResetter());
			int popups = Install();
			if (popups == 0)
			{
				throw new InvalidOperationException("UnitModel.MakeDamageEffect was not patched");
			}
		}

		public override void OnConfigChanged(string key)
		{
			if (string.Equals(key, DamageState.KeyEnabled, StringComparison.Ordinal))
			{
				DamageState.ResetAll();
			}
			else if (string.Equals(key, DamageState.KeySweep, StringComparison.Ordinal))
			{
				BloodTracker.ForceSweepSoon();
			}
		}

		[MethodImpl(MethodImplOptions.NoInlining)]
		private static int Install()
		{
			HarmonyInstance harmony = HarmonyInstance.Create(HarmonyId);
			BindingFlags pub = BindingFlags.Public | BindingFlags.Static;
			HarmonyMethod popup = N.PatchUtil.WithPriority(typeof(PopupPatch).GetMethod("Prefix", pub), Priority.Last);
			HarmonyMethod bloodPre = new HarmonyMethod(typeof(BloodPatch).GetMethod("Prefix", pub));
			HarmonyMethod bloodPost = new HarmonyMethod(typeof(BloodPatch).GetMethod("Postfix", pub));
			HarmonyMethod sweep = new HarmonyMethod(typeof(SweepPatch).GetMethod("Postfix", pub));

			int n1 = PatchMakeDamageEffect(harmony, popup);

			// Exactly ONE view type is patched, otherwise blood is counted twice. PassageObject is the last link of the
			// chain (called only when an object is really created); SefiraMapLayer is the fallback.
			string[] viewTypes = new string[] { "PassageObject", "SefiraMapLayer" };
			int n2 = 0;
			for (int i = 0; i < viewTypes.Length && n2 == 0; i++)
			{
				n2 = PatchBloodAdd(harmony, N.TypeCache.Resolve(viewTypes[i]), bloodPre, bloodPost);
			}
			if (n2 == 0)
			{
				N.ULog.Error(Id, "AddBloodMapObject(BloodMapObjectModel model) not patched: blood limit is inactive");
			}

			int n3 = PatchPostfixNoArgs(harmony, N.TypeCache.Resolve("EffectLayer"), "Update", sweep);
			if (n3 == 0)
			{
				N.ULog.Error(Id, "EffectLayer.Update not patched: blood lifetime sweep is inactive");
			}

			PopupPatch.FlushOk = n3 > 0;
			int n4 = 0;
			try
			{
				MethodInfo apply = typeof(EffectLayer).GetMethod("Apply", BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(EffectInvoker), typeof(EffectLifetimeType), typeof(float) }, null);
				if (!object.ReferenceEquals(apply, null))
				{
					harmony.Patch(apply, null, new HarmonyMethod(typeof(PopupPatch).GetMethod("ApplyPostfix", pub)), null);
					n4 = 1;
				}
			}
			catch (Exception ex)
			{
				N.ULog.Error(Id, "EffectLayer.Apply not patched: " + ex.Message);
			}
			PopupPatch.LifeOk = n4 > 0;
			N.ULog.Info(Id, "patched MakeDamageEffect " + n1 + ", AddBloodMapObject " + n2 + ", EffectLayer.Update " + n3 + ", EffectLayer.Apply " + n4);
			return n1;
		}

		// UnitModel.MakeDamageEffect(RwbpType, float, DefenseInfo.Type): the only vanilla game-path caller of DamageEffect.Invoker.
		private static int PatchMakeDamageEffect(HarmonyInstance harmony, HarmonyMethod prefix)
		{
			MethodBase target = N.PatchUtil.Resolve(Id, typeof(UnitModel), "MakeDamageEffect", new Type[] { typeof(RwbpType), typeof(float), typeof(DefenseInfo.Type) });
			if (object.ReferenceEquals(target, null))
			{
				return 0;
			}
			return N.PatchUtil.Install(harmony, Id, target, prefix, null) ? 1 : 0;
		}

		private static int PatchBloodAdd(HarmonyInstance harmony, Type t, HarmonyMethod prefix, HarmonyMethod postfix)
		{
			if (object.ReferenceEquals(t, null))
			{
				return 0;
			}
			BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
			MethodInfo[] methods = t.GetMethods(flags);
			int count = 0;
			for (int i = 0; i < methods.Length; i++)
			{
				if (methods[i].Name != "AddBloodMapObject")
				{
					continue;
				}
				ParameterInfo[] ps = methods[i].GetParameters();
				if (ps.Length != 1)
				{
					continue;
				}
				if (ps[0].ParameterType.Name != "BloodMapObjectModel")
				{
					continue;
				}
				if (ps[0].Name != "model")
				{
					continue;
				}
				if (N.PatchUtil.Install(harmony, Id, methods[i], prefix, postfix))
				{
					count++;
				}
			}
			return count;
		}

		private static int PatchPostfixNoArgs(HarmonyInstance harmony, Type t, string name, HarmonyMethod postfix)
		{
			if (object.ReferenceEquals(t, null))
			{
				N.ULog.Error(Id, "type not found for " + name);
				return 0;
			}
			BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
			MethodInfo[] methods = t.GetMethods(flags);
			int count = 0;
			for (int i = 0; i < methods.Length; i++)
			{
				if (methods[i].Name != name)
				{
					continue;
				}
				if (methods[i].GetParameters().Length != 0)
				{
					continue;
				}
				if (N.PatchUtil.Install(harmony, Id, methods[i], null, postfix))
				{
					count++;
				}
			}
			return count;
		}
	}

	// Registered with Core: day-end reset of per-session state.
	public sealed class DamageResetter : N.IResettable
	{
		public void ResetState()
		{
			DamageState.ResetAll();
		}
	}

	// Config handles and counters shared by all patches of the module.
	public static class DamageState
	{
		public const string KeyEnabled = "DamageEffectThrottle.Enabled";
		public const string KeyPopupFrame = "DamageEffectThrottle.MaxPopupsPerFrame";
		public const string KeyPopupSecond = "DamageEffectThrottle.MaxPopupsPerSecond";
		public const string KeyBloodMax = "DamageEffectThrottle.MaxBloodPerPassage";
		public const string KeyBloodLife = "DamageEffectThrottle.BloodLifetimeSeconds";
		public const string KeySweep = "DamageEffectThrottle.SweepInterval";
		public const string KeyDestroy = "DamageEffectThrottle.DestroyInsteadOfHide";
		public const string KeyMerge = "DamageEffectThrottle.MergePopups";
		public const string KeyMergeWindow = "DamageEffectThrottle.MergeWindow";
		public const string KeyStack = "DamageEffectThrottle.StackPopups";
		public const string KeyStackRows = "DamageEffectThrottle.StackRows";
		public const string KeyStackStep = "DamageEffectThrottle.StackStep";

		public static N.Flag Enabled;
		public static N.IntParam PopupsPerFrame;
		public static N.IntParam PopupsPerSecond;
		public static N.IntParam BloodMax;
		public static N.FloatParam BloodLife;
		public static N.FloatParam SweepInterval;
		public static N.Flag DestroyInstead;
		public static N.Flag Merge;
		public static N.FloatParam MergeWindow;
		public static N.Flag Stack;
		public static N.IntParam StackRows;
		public static N.FloatParam StackStep;

		public static N.Counter CPopupAllowed;
		public static N.Counter CPopupSkipped;
		public static N.Counter CPopupMerged;
		public static N.Counter CPopupStacked;
		public static N.Counter CPopupQueued;
		public static N.Counter CPopupFlushed;
		public static N.Counter CBloodCreated;
		public static N.Counter CBloodReplaced;
		public static N.Counter CBloodExpired;

		public static void Bind()
		{
			Enabled = N.Config.BindFlag(KeyEnabled, true, "Master switch. Off: every patch of this module passes through to vanilla.");
			PopupsPerFrame = N.Config.BindInt(KeyPopupFrame, 6, 1, 50, 1, "Damage popups allowed per frame.");
			PopupsPerSecond = N.Config.BindInt(KeyPopupSecond, 60, 1, 500, 5, "Damage popups allowed per real second.");
			BloodMax = N.Config.BindInt(KeyBloodMax, 10, 0, 100, 1, "Living blood splashes per passage; the oldest is removed when exceeded. 0 = no limit.");
			BloodLife = N.Config.BindFloat(KeyBloodLife, 60f, 0f, 600f, 5f, "Seconds of game time before a blood splash is removed. 0 = never.");
			SweepInterval = N.Config.BindFloat(KeySweep, 5f, 0.5f, 60f, 0.5f, "Seconds between blood lifetime sweeps.");
			DestroyInstead = N.Config.BindFlag(KeyDestroy, true, "Destroy removed splashes (true) or only hide them (false; use if MissingReferenceException appears).");
			Merge = N.Config.BindFlag(KeyMerge, true, "Hits on one unit of the same damage type within the merge window add up in one popup instead of a new popup per hit (same totals).");
			// A reused (pooled) popup is detected by its text reference and instance id, so the window may outlast short popup lives.
			MergeWindow = N.Config.BindFloat(KeyMergeWindow, 1f, 0.1f, 2f, 0.05f, "Seconds of real time after a popup appears during which later hits are added to it.");
			Stack = N.Config.BindFlag(KeyStack, true, "A new popup that would cover a living popup moves up one row so numbers do not overlap. Works only with MergePopups on.");
			StackRows = N.Config.BindInt(KeyStackRows, 6, 1, 8, 1, "Rows a popup may move up to; when all are taken the hit adds to the unit's living popup of the same type, else the popup takes the row with most room. Hits over the popup budget are queued and shown in later frames.");
			StackStep = N.Config.BindFloat(KeyStackStep, 0.5f, 0.3f, 1f, 0.05f, "Row height and overlap width as a share of the popup's number box; smaller packs rows closer.");

			CPopupAllowed = N.Counters.Get("DamageEffectThrottle", "popupsAllowed");
			CPopupSkipped = N.Counters.Get("DamageEffectThrottle", "popupsSkipped");
			CPopupMerged = N.Counters.Get("DamageEffectThrottle", "popupsMerged");
			CPopupStacked = N.Counters.Get("DamageEffectThrottle", "popupsStacked");
			CPopupQueued = N.Counters.Get("DamageEffectThrottle", "popupsQueued");
			CPopupFlushed = N.Counters.Get("DamageEffectThrottle", "popupsFlushed");
			CBloodCreated = N.Counters.Get("DamageEffectThrottle", "bloodCreated");
			CBloodReplaced = N.Counters.Get("DamageEffectThrottle", "bloodReplaced");
			CBloodExpired = N.Counters.Get("DamageEffectThrottle", "bloodExpired");
		}

		public static void ResetAll()
		{
			BloodTracker.Reset();
			PopupPatch.Reset();
		}
	}

	// ---------- Damage popups ----------

	public sealed class DamageBudget
	{
		private int frame = -1;
		private int usedFrame = 0;
		private float windowStart = 0f;
		private int usedWindow = 0;

		public bool TryTake(int perFrame, int perSecond)
		{
			int f = Time.frameCount;
			if (f != frame)
			{
				frame = f;
				usedFrame = 0;
			}
			float now = Time.unscaledTime;
			if (now - windowStart >= 1f || now < windowStart)
			{
				windowStart = now;
				usedWindow = 0;
			}
			if (usedFrame >= perFrame || usedWindow >= perSecond)
			{
				return false;
			}
			usedFrame++;
			usedWindow++;
			return true;
		}

		public void Reset()
		{
			frame = -1;
			usedFrame = 0;
			windowStart = 0f;
			usedWindow = 0;
		}
	}

	// Last popup per unit, for merging later hits into it.
	public sealed class PopupEntry
	{
		public DamageEffect Fx;
		public int Id;
		public RwbpType Kind;
		public DefenseInfo.Type Defense;
		public int Sum;
		public float Born;
		public string Text;
		public PopupEntry Next;
		public UnitModel Unit;
		public int Pending;
		public bool Queued;
		public float QueuedAt;
		public float Life;
		public bool Unscaled;
		public float BornScaled;
	}

	// A living popup, for stacking.
	public struct LiveFx
	{
		public DamageEffect Fx;
		public int Id;
	}

	public static class PopupPatch
	{
		private static DamageBudget budget = new DamageBudget();
		private static readonly Dictionary<UnitModel, PopupEntry> last = new Dictionary<UnitModel, PopupEntry>();
		private static readonly List<LiveFx> live = new List<LiveFx>(64);
		private static readonly Dictionary<int, PopupEntry> byId = new Dictionary<int, PopupEntry>();
		private static readonly List<PopupEntry> queue = new List<PopupEntry>(32);
		private static bool rowLogged;
		private static bool warnLogged;
		private static float rowH1;
		private static float rowW1;
		private static int fullFrame = -1;
		private static UnitModel fullUnit;
		private static bool fullValue;
		public static bool FlushOk;
		public static bool LifeOk;
		private static EffectInvoker applyFx;
		private static float applyLife;
		private static bool applyUnscaled;

		// EffectLayer.Apply registers each effect's lifetime; remembered so a popup near its end is not merged into.
		public static void ApplyPostfix(EffectInvoker script, EffectLifetimeType type, float lifeTime)
		{
			applyFx = script;
			applyLife = lifeTime;
			applyUnscaled = type != EffectLifetimeType.NORMAL;
		}

		// Remaining life of the popup in seconds of its own clock; large when unknown.
		private static float Remaining(PopupEntry e)
		{
			if (e.Life <= 0f)
			{
				return 100f;
			}
			float age = e.Unscaled ? Time.unscaledTime - e.Born : Time.time - e.BornScaled;
			return e.Life - age;
		}

		private static void WarnOnce(string where, Exception ex)
		{
			if (warnLogged)
			{
				return;
			}
			warnLogged = true;
			N.ULog.Warn(DamageModule.Id, where + ": " + ex.GetType().Name + " " + ex.Message);
		}

		public static void Reset()
		{
			budget.Reset();
			last.Clear();
			live.Clear();
			byId.Clear();
			queue.Clear();
		}

		private static PopupEntry GetEntry(UnitModel unit, RwbpType kind, DefenseInfo.Type defense)
		{
			PopupEntry first;
			PopupEntry n = null;
			if (last.TryGetValue(unit, out first))
			{
				n = Find(first, kind, defense);
			}
			if (n == null)
			{
				n = new PopupEntry();
				n.Unit = unit;
				n.Kind = kind;
				n.Defense = defense;
				n.Next = first;
				last[unit] = n;
			}
			return n;
		}

		// Vanilla body of MakeDamageEffect (research check + DamageEffect.Invoker), then stacking; remembers the popup in n.
		private static void Create(PopupEntry n, int amount, float now)
		{
			if (!(ResearchDataModel.instance.IsUpgradedAbility("damage_text") || (GlobalGameManager.instance.gameMode == GameMode.TUTORIAL && GlobalGameManager.instance.tutorialStep > 1)))
			{
				return;
			}
			applyFx = null;
			DamageEffect fx = DamageEffect.Invoker(n.Unit.GetMovableNode(), n.Kind, amount, n.Defense, n.Unit);
			if (fx == null)
			{
				return;
			}
			PopupEntry cur;
			if (n.Id != 0 && byId.TryGetValue(n.Id, out cur) && object.ReferenceEquals(cur, n))
			{
				byId.Remove(n.Id);
			}
			n.Fx = fx;
			n.Id = fx.GetInstanceID();
			n.Sum = amount;
			n.Born = now;
			n.BornScaled = Time.time;
			bool known = LifeOk && object.ReferenceEquals(applyFx, fx);
			n.Life = known ? applyLife : 0f;
			n.Unscaled = known ? applyUnscaled : true;
			n.Text = fx.DamageCount != null ? fx.DamageCount.text : null;
			PopupEntry old;
			if (byId.TryGetValue(n.Id, out old) && !object.ReferenceEquals(old, n) && old.Id == n.Id)
			{
				old.Fx = null;
			}
			byId[n.Id] = n;
			if (DamageState.Stack.On)
			{
				try
				{
					StackPopup(fx, n.Kind);
				}
				catch (Exception ex)
				{
					WarnOnce("stack", ex);
				}
			}
		}

		// Called every frame from the EffectLayer.Update postfix: hits that were over budget get their own popup, oldest first.
		public static void Flush()
		{
			if (queue.Count == 0)
			{
				return;
			}
			float now = Time.unscaledTime;
			int k = 0;
			bool open = true;
			for (int i = 0; i < queue.Count; i++)
			{
				PopupEntry n = queue[i];
				if (n.Pending == 0)
				{
					n.Queued = false;
					continue;
				}
				if (now - n.QueuedAt > 2f * DamageState.MergeWindow.Value)
				{
					n.Pending = 0;
					n.Queued = false;
					DamageState.CPopupSkipped.Inc();
					continue;
				}
				if (open && !budget.TryTake(DamageState.PopupsPerFrame.Value, DamageState.PopupsPerSecond.Value))
				{
					open = false;
				}
				if (!open)
				{
					queue[k] = n;
					k++;
					continue;
				}
				int amount = n.Pending;
				n.Pending = 0;
				n.Queued = false;
				try
				{
					if (n.Unit == null || n.Unit.GetMovableNode() == null)
					{
						DamageState.CPopupSkipped.Inc();
						continue;
					}
					DamageState.CPopupAllowed.Inc();
					DamageState.CPopupFlushed.Inc();
					Create(n, amount, now);
				}
				catch (Exception ex)
				{
					WarnOnce("flush", ex);
				}
			}
			if (k < queue.Count)
			{
				queue.RemoveRange(k, queue.Count - k);
			}
		}

		// One entry per damage type and defense of a unit (a chain from last[unit]); BFP heals alternate HP and SP types.
		private static PopupEntry Find(PopupEntry head, RwbpType kind, DefenseInfo.Type defense)
		{
			for (PopupEntry e = head; e != null; e = e.Next)
			{
				if (e.Kind == kind && e.Defense == defense)
				{
					return e;
				}
			}
			return null;
		}

		private static void MergeInto(PopupEntry e, float value)
		{
			e.Sum += (int)value;
			e.Fx.DamageCount.text = e.Sum.ToString();
			e.Text = e.Fx.DamageCount.text;
			DamageState.CPopupMerged.Inc();
		}

		private static bool Alive(PopupEntry e)
		{
			return e.Fx != null && e.Fx.GetInstanceID() == e.Id && e.Fx.gameObject.activeInHierarchy && e.Fx.DamageCount != null
				&& object.ReferenceEquals(e.Fx.DamageCount.text, e.Text);
		}

		// Drops dead entries; keeps one entry per instance id.
		private static bool Compact(int id)
		{
			bool listed = false;
			int k = 0;
			for (int i = 0; i < live.Count; i++)
			{
				LiveFx l = live[i];
				if (l.Fx == null || l.Fx.GetInstanceID() != l.Id || !l.Fx.gameObject.activeInHierarchy)
				{
					continue;
				}
				if (l.Id == id)
				{
					if (listed)
					{
						continue;
					}
					listed = true;
				}
				live[k] = l;
				k++;
			}
			if (k < live.Count)
			{
				live.RemoveRange(k, live.Count - k);
			}
			return listed;
		}

		// Smallest vertical distance from y to a living popup that overlaps x; float.MaxValue when none.
		private static float Gap(float x, float y, float w, DamageEffect self)
		{
			float best = float.MaxValue;
			for (int i = 0; i < live.Count; i++)
			{
				DamageEffect o = live[i].Fx;
				if (object.ReferenceEquals(o, self))
				{
					continue;
				}
				Vector3 q = o.transform.position;
				if (Mathf.Abs(q.x - x) < w)
				{
					float d = Mathf.Abs(q.y - y);
					if (d < best)
					{
						best = d;
					}
				}
			}
			return best;
		}

		// True when every row above the unit's spot is taken (row size from the last measured popup).
		private static bool ColumnFull(UnitModel unit)
		{
			int f = Time.frameCount;
			if (f == fullFrame && object.ReferenceEquals(unit, fullUnit))
			{
				return fullValue;
			}
			fullFrame = f;
			fullUnit = unit;
			fullValue = ColumnFullNow(unit);
			return fullValue;
		}

		private static bool ColumnFullNow(UnitModel unit)
		{
			if (rowH1 <= 0f)
			{
				return false;
			}
			MovableObjectNode m = unit.GetMovableNode();
			if (m == null)
			{
				return false;
			}
			Vector3 p = m.GetCurrentViewPosition();
			float s = Mathf.Abs(m.currentScale);
			float h = rowH1 * s;
			float w = rowW1 * s;
			Compact(0);
			int rows = DamageState.StackRows.Value;
			for (int r = 0; r < rows; r++)
			{
				if (Gap(p.x, p.y + r * h, w, null) >= h)
				{
					return false;
				}
			}
			return true;
		}

		// Moves fx up to the lowest row where no living popup covers it; all popups rise at one speed, so rows stay apart.
		private static void StackPopup(DamageEffect fx, RwbpType kind)
		{
			int id = fx.GetInstanceID();
			bool listed = Compact(id);
			Transform t = fx.transform;
			Vector3 p = t.position;
			float h = 0f;
			float w = 0f;
			if (fx.DamageCount != null)
			{
				RectTransform rt = fx.DamageCount.rectTransform;
				h = rt.rect.height * Mathf.Abs(rt.lossyScale.y) * DamageState.StackStep.Value;
				w = rt.rect.width * Mathf.Abs(rt.lossyScale.x) * DamageState.StackStep.Value;
			}
			if (h <= 0f)
			{
				h = 0.5f * Mathf.Abs(t.lossyScale.y);
			}
			if (w <= 0f)
			{
				w = 2f * h;
			}
			// row size per unit scale (localScale = node currentScale); vanilla types only, BFP shrinks its own popups
			float sc = Mathf.Abs(t.localScale.y);
			if (sc > 0f && (int)kind >= 1 && (int)kind <= 5)
			{
				rowH1 = h / sc;
				rowW1 = w / sc;
			}
			if (!rowLogged)
			{
				rowLogged = true;
				N.ULog.Info(DamageModule.Id, "popup row h=" + h + " w=" + w + " scale=" + t.lossyScale.y);
			}
			int rows = DamageState.StackRows.Value;
			int row = 0;
			float room = -1f;
			for (int r = 0; r < rows; r++)
			{
				float g = Gap(p.x, p.y + r * h, w, fx);
				if (g >= h)
				{
					row = r;
					break;
				}
				if (g > room)
				{
					room = g;
					row = r;
				}
			}
			if (row > 0)
			{
				t.position = new Vector3(p.x, p.y + row * h, p.z);
				DamageState.CPopupStacked.Inc();
			}
			if (!listed)
			{
				LiveFx n = new LiveFx();
				n.Fx = fx;
				n.Id = id;
				live.Add(n);
			}
		}

		// MakeDamageEffect returns void, so skipping it returns nothing to its caller. With merging on, the vanilla body
		// (UnitModel.MakeDamageEffect: research check + DamageEffect.Invoker) runs here so the popup can be remembered.
		public static bool Prefix(UnitModel __instance, RwbpType type, float value, DefenseInfo.Type defense)
		{
			bool invoked = false;
			try
			{
				if (!DamageState.Enabled.On)
				{
					return true;
				}
				bool merge = DamageState.Merge.On && __instance != null;
				float now = Time.unscaledTime;
				PopupEntry e = null;
				if (merge)
				{
					PopupEntry head;
					e = last.TryGetValue(__instance, out head) ? Find(head, type, defense) : null;
					if (e != null && !Alive(e))
					{
						e = null;
					}
					if (e != null)
					{
						float age = now - e.Born;
						bool lasting = Remaining(e) > 0.25f;
						bool young = lasting && age >= 0f && age < DamageState.MergeWindow.Value;
						bool full = !young && lasting && age < 2f * DamageState.MergeWindow.Value && DamageState.Stack.On && ColumnFull(__instance);
						if (young || full)
						{
							MergeInto(e, value);
							return false;
						}
					}
				}
				if (!budget.TryTake(DamageState.PopupsPerFrame.Value, DamageState.PopupsPerSecond.Value))
				{
					// over budget: queued; Flush shows the sum in a later frame
					if (merge && FlushOk)
					{
						PopupEntry q = GetEntry(__instance, type, defense);
						q.Pending += (int)value;
						if (!q.Queued)
						{
							q.Queued = true;
							q.QueuedAt = now;
							queue.Add(q);
						}
						DamageState.CPopupQueued.Inc();
						return false;
					}
					DamageState.CPopupSkipped.Inc();
					return false;
				}
				DamageState.CPopupAllowed.Inc();
				if (!merge)
				{
					return true;
				}
				invoked = true;
				PopupEntry n = GetEntry(__instance, type, defense);
				int amount = (int)value + n.Pending;
				n.Pending = 0;
				Create(n, amount, now);
				return false;
			}
			catch (Exception)
			{
				// never a second popup for one hit
				return !invoked;
			}
		}
	}

	// ---------- Blood ----------

	public class BloodEntry
	{
		public GameObject Go;
		public float Born;
	}

	public static class BloodTracker
	{
		private static readonly object NoPassage = new object();
		private static Dictionary<object, List<BloodEntry>> perPassage = new Dictionary<object, List<BloodEntry>>();
		private static float nextSweep = 0f;

		public static object KeyOf(BloodMapObjectModel model)
		{
			if (model == null || model.passage == null)
			{
				return NoPassage;
			}
			return model.passage;
		}

		public static List<BloodEntry> GetList(object key, bool create)
		{
			List<BloodEntry> list;
			if (perPassage.TryGetValue(key, out list))
			{
				return list;
			}
			if (!create)
			{
				return null;
			}
			list = new List<BloodEntry>();
			perPassage[key] = list;
			return list;
		}

		public static void Remove(BloodEntry e)
		{
			if (e.Go == null)
			{
				return;
			}
			if (DamageState.DestroyInstead.On)
			{
				UnityEngine.Object.Destroy(e.Go);
			}
			else
			{
				e.Go.SetActive(false);
			}
		}

		// Drops all references; the game itself destroys bloodNode at the end of the day. Nothing is destroyed here.
		public static void Reset()
		{
			perPassage.Clear();
			nextSweep = 0f;
		}

		public static void ForceSweepSoon()
		{
			nextSweep = 0f;
		}

		// Called from the EffectLayer.Update postfix; cheaply skipped by time.
		public static void Sweep()
		{
			float now = Time.time;
			if (now < nextSweep)
			{
				return;
			}
			nextSweep = now + DamageState.SweepInterval.Value;

			float life = DamageState.BloodLife.Value;
			List<object> empty = null;
			foreach (KeyValuePair<object, List<BloodEntry>> kv in perPassage)
			{
				List<BloodEntry> list = kv.Value;
				for (int i = list.Count - 1; i >= 0; i--)
				{
					BloodEntry e = list[i];
					if (e.Go == null)
					{
						list.RemoveAt(i);
					}
					else if (life > 0f && now - e.Born >= life)
					{
						Remove(e);
						list.RemoveAt(i);
						DamageState.CBloodExpired.Inc();
					}
				}
				if (list.Count == 0)
				{
					if (empty == null)
					{
						empty = new List<object>();
					}
					empty.Add(kv.Key);
				}
			}
			if (empty != null)
			{
				for (int i = 0; i < empty.Count; i++)
				{
					perPassage.Remove(empty[i]);
				}
			}
		}
	}

	public static class BloodPatch
	{
		// The parameter name must match the original ("model").
		public static bool Prefix(BloodMapObjectModel model)
		{
			try
			{
				if (!DamageState.Enabled.On)
				{
					return true;
				}
				int cap = DamageState.BloodMax.Value;
				if (cap <= 0)
				{
					return true;
				}

				List<BloodEntry> list = BloodTracker.GetList(BloodTracker.KeyOf(model), false);
				if (list == null)
				{
					return true;
				}

				for (int i = list.Count - 1; i >= 0; i--)
				{
					if (list[i].Go == null)
					{
						list.RemoveAt(i);
					}
				}
				// Make room for the new splash: the oldest (list head) is removed.
				while (list.Count >= cap)
				{
					BloodTracker.Remove(list[0]);
					list.RemoveAt(0);
					DamageState.CBloodReplaced.Inc();
				}
				return true;
			}
			catch (Exception)
			{
				return true;
			}
		}

		public static void Postfix(BloodMapObjectModel model)
		{
			try
			{
				if (!DamageState.Enabled.On)
				{
					return;
				}
				if (SefiraMapLayer.instance == null || SefiraMapLayer.instance.bloodNode == null)
				{
					return;
				}
				Transform node = SefiraMapLayer.instance.bloodNode.transform;
				int n = node.childCount;
				int stop = n - 6;
				if (stop < 0)
				{
					stop = 0;
				}
				for (int i = n - 1; i >= stop; i--)
				{
					Transform child = node.GetChild(i);
					BloodMapObject bo = child.GetComponent<BloodMapObject>();
					if (bo == null)
					{
						continue;
					}
					if (!object.ReferenceEquals(bo.model, model))
					{
						continue;
					}

					BloodEntry e = new BloodEntry();
					e.Go = child.gameObject;
					e.Born = Time.time;
					BloodTracker.GetList(BloodTracker.KeyOf(model), true).Add(e);
					DamageState.CBloodCreated.Inc();
					return;
				}
			}
			catch (Exception)
			{
			}
		}
	}

	public static class SweepPatch
	{
		public static void Postfix()
		{
			try
			{
				if (!DamageState.Enabled.On)
				{
					return;
				}
				PopupPatch.Flush();
				BloodTracker.Sweep();
			}
			catch (Exception)
			{
			}
		}
	}
}
