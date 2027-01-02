using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using VoK.Sdk;
using VoK.Sdk.Ddo;
using VoK.Sdk.Ddo.Enums;
using VoK.Sdk.Events;
// DH5-PORT: removed using VoK.Sdk.Plugins (no IPluginUI in DH5)
using VoK.Sdk.Properties;

[assembly: CompilationRelaxations(8)]
[assembly: RuntimeCompatibility(WrapNonExceptionThrows = true)]
[assembly: Debuggable(DebuggableAttribute.DebuggingModes.Default | DebuggableAttribute.DebuggingModes.DisableOptimizations | DebuggableAttribute.DebuggingModes.IgnoreSymbolStoreSequencePoints | DebuggableAttribute.DebuggingModes.EnableEditAndContinue)]
[assembly: AssemblyCompany("RotationHelper")]
[assembly: AssemblyConfiguration("Debug")]
[assembly: AssemblyFileVersion("1.0.0.0")]
[assembly: AssemblyInformationalVersion("1.0.0")]
[assembly: AssemblyProduct("RotationHelper")]
[assembly: AssemblyTitle("RotationHelper")]
[assembly: TargetPlatform("Windows7.0")]
[assembly: SupportedOSPlatform("Windows7.0")]
[assembly: AssemblyVersion("1.0.0.0")]
namespace RotationHelper;

// Legacy buff list (buffs.json). The active buff path is RotationAbility in
// BuffOrder; this type is kept only so old profiles still load and show status.
public class AutoBuffConfig
{
	public string Name { get; set; }

	public uint ActionDid { get; set; }

	public uint? EffectDid { get; set; }

	public int DurationSeconds { get; set; }

	public int RecastThresholdSeconds { get; set; } = 30;

	public uint CommandValue { get; set; }

	public bool Enabled { get; set; } = true;

	public bool DisableInPublic { get; set; }
}
public class AutoBuffStatus
{
	public AutoBuffConfig Config { get; set; }

	public bool IsActive { get; set; }

	public int RemainingSeconds { get; set; }

	public string State { get; set; } = "Unknown";

	public DateTime LastFired { get; set; } = DateTime.MinValue;
}
public class BuffManager : IDisposable
{
	private readonly IDdoGameDataProvider _gameDataProvider;

	private readonly IGameDataProvider _gameData;

	private readonly IPropertyMaster _propertyMaster;

	private readonly Action<string> _log;

	private readonly string _configDir;

	private System.Threading.Timer _maintenanceTimer;

	private int _tickRunning;

	private volatile bool _disposed;

	private bool _progressActive;

	private int _zoneChangeCount;

	private int _lastZoneChangeCount;

	private readonly Dictionary<uint, DateTime> _lastFired = new Dictionary<uint, DateTime>();

	private bool _stancesInitialized;

	public BuffProfile Profile { get; private set; } = new BuffProfile();

	public bool DisableInPublicAreas { get; set; }

	// Called when the tracker learns a spell DID -> effect DID pair.
	public Action<uint, uint> OnEffectDidCaptured { get; set; }

	public List<uint> EnabledZoneDids { get; set; } = new List<uint>();

	internal IEntity _currentEntity;
	internal IEntity _selectedObject;
	internal IReadOnlyList<IEntity> _entities = System.Array.Empty<IEntity>();

	internal void UpdateCache(IEntity currentEntity, IEntity selectedObject, IReadOnlyList<IEntity> entities)
	{
		_currentEntity = currentEntity;
		_selectedObject = selectedObject;
		if (entities != null)
		{
			_entities = entities;
		}
	}


	private readonly IDdoEventProvider _eventProvider;

	// Single effect tracker: one entry per active effect, keyed by EffectId.
	// Filled by the effect events and reconciled with the game's effect store
	// (GetActiveEffects) by SyncFromStore. Every buff/effect check reads from here.
	private readonly ConcurrentDictionary<int, BuffEffectState> _activeEffects = new ConcurrentDictionary<int, BuffEffectState>();

	private readonly object _trackerLock = new object();

	private DateTime _lastStoreSyncUtc = DateTime.MinValue;

	private uint _lastAreaDid;

	private readonly GameDataCache _gameCache;

	private const uint PropEffectSpellDid = 268438963u;

	private const uint PropEffectHarmful = 268438089u;

	private sealed class EffectTemplateInfo
	{
		public uint SpellDid;

		public bool Harmful;

		public string Name;
	}

	private readonly ConcurrentDictionary<int, EffectTemplateInfo> _effectTemplateCache = new ConcurrentDictionary<int, EffectTemplateInfo>();

	public BuffManager(IDdoGameDataProvider gameDataProvider, IDdoEventProvider eventProvider, string configDir, Action<string> log, GameDataCache gameCache = null)
	{
		_gameDataProvider = gameDataProvider;
		_gameData = gameDataProvider;
		_propertyMaster = _gameData?.PropertyMaster;
		_configDir = configDir;
		_eventProvider = eventProvider;
		_log = log;
		_gameCache = gameCache;
	}

	public void Initialize()
	{
		SubscribeEvents();
		LoadProfile();
		_maintenanceTimer = new System.Threading.Timer(delegate
		{
			MaintenanceTick();
		}, null, 5000, 1500);
		_log("BuffManager initialized");
	}

	public void Shutdown()
	{
		_disposed = true;
		_maintenanceTimer?.Dispose();
		_maintenanceTimer = null;
		SaveProfile();
	}

	public void Dispose()
	{
		Shutdown();
	}

	private void SubscribeEvents()
	{
		IDdoEventProvider eventProvider = _eventProvider;
		if (eventProvider != null)
		{
			eventProvider.OnLogin.AddHandler(delegate
			{
				_log("BuffManager: OnLogin — resetting state");
				_lastFired.Clear();
				lock (_trackerLock)
				{
					_activeEffects.Clear();
				}
				_lastStoreSyncUtc = DateTime.MinValue;
				_lastAreaDid = 0u;
				_stancesInitialized = false;
				_zoneChangeCount = 0;
				_lastZoneChangeCount = 0;
				LoadProfile();
				return Task.CompletedTask;
			});
			eventProvider.OnLogout.AddHandler(delegate
			{
				_log("BuffManager: OnLogout — saving profile");
				SaveProfile();
				_lastFired.Clear();
				lock (_trackerLock)
				{
					_activeEffects.Clear();
				}
				_lastStoreSyncUtc = DateTime.MinValue;
				_stancesInitialized = false;
				return Task.CompletedTask;
			});
			eventProvider.OnProgressStart.AddHandler(delegate
			{
				_progressActive = true;
				return Task.CompletedTask;
			});
			eventProvider.OnProgressStop.AddHandler(delegate
			{
				_progressActive = false;
				return Task.CompletedTask;
			});
			eventProvider.OnMapAreaChange.AddHandler(delegate(uint newAreaDid)
			{
				if (newAreaDid == _lastAreaDid)
				{
					return Task.CompletedTask;
				}
				_lastAreaDid = newAreaDid;
				Interlocked.Increment(ref _zoneChangeCount);
				_log($"BuffManager: area change detected (0x{newAreaDid:X8})");
				return Task.CompletedTask;
			});
			eventProvider.OnEffectExpress.AddHandler(delegate(IEffectExpress effect)
			{
				try
				{
					if (effect != null)
					{
						int effectId = effect.EffectId.GetValueOrDefault();
						if (effectId != 0)
						{
							DateTime now = DateTime.UtcNow;
							float duration = (effect.Duration.HasValue && effect.Duration.Value > 0f) ? effect.Duration.Value : -1f;
							BuffEffectState state = new BuffEffectState
							{
								EffectId = effectId,
								EffectDid = effect.EffectDid,
								Duration = duration,
								OriginalDuration = duration,
								IsPaused = false,
								ApplicationTimeUtc = now,
								LastUpdateUtc = now
							};
							if (duration > 0f)
							{
								// ApplicationTimestamp is an offset from the client notification time.
								state.ExpirationUtc = now.AddSeconds((double)duration + effect.ApplicationTimestamp.GetValueOrDefault());
							}
							state.StackSize = Math.Max(1, effect.StackSize ?? 1);
							state.AblativeReduction = effect.AblativeReduction ?? 0;
							state.AblativeResistance = effect.AblativeResistance ?? 0;
							FillEffectInfo(state, effect.Properties);
							lock (_trackerLock)
							{
								_activeEffects[effectId] = state;
							}
							RememberSpellDid(state);
						}
					}
				}
				catch (Exception ex)
				{
					_log("BuffManager: OnEffectExpress error " + ex.Message);
				}
				return Task.CompletedTask;
			});
			eventProvider.OnEffectSuppress.AddHandler(delegate(int effectId)
			{
				try
				{
					lock (_trackerLock)
					{
						_activeEffects.TryRemove(effectId, out var _);
					}
				}
				catch (Exception ex)
				{
					_log("BuffManager: OnEffectSuppress error " + ex.Message);
				}
				return Task.CompletedTask;
			});
			eventProvider.OnEffectUpdateDuration.AddHandler(delegate(IEffectUpdateDuration update)
			{
				try
				{
					if (update == null)
					{
						return Task.CompletedTask;
					}
					BuffEffectState state = null;
					lock (_trackerLock)
					{
						if (!_activeEffects.TryGetValue(update.EffectId, out state))
						{
							// The effect landed before this plugin saw the express event (for example after a reload).
							IActiveEffect storeEffect = FindInStore(update.EffectId);
							if (storeEffect != null)
							{
								state = CreateFromStore(storeEffect, DateTime.UtcNow);
								_activeEffects[update.EffectId] = state;
							}
						}
						if (state != null)
						{
							if (update.OriginalDuration > 0f)
							{
								state.OriginalDuration = update.OriginalDuration;
							}
							state.Duration = (update.RemainingSeconds < 0) ? -1f : (float)update.RemainingSeconds;
							state.IsPaused = update.IsPaused;
							state.HasDurationUpdate = true;
							state.ExpirationUtc = null;
							state.LastUpdateUtc = DateTime.UtcNow;
						}
					}
					if (state != null)
					{
						RememberSpellDid(state);
					}
				}
				catch (Exception ex)
				{
					_log("BuffManager: OnEffectUpdateDuration error " + ex.Message);
				}
				return Task.CompletedTask;
			});
			// Ablative points drop as hits land. The express/store value can lag,
			// so subtract here for a live number in the HUD.
			eventProvider.OnEffectAblativeUse.AddHandler(delegate(IEffectAblativeUse use)
			{
				try
				{
					if (use != null && use.EffectId != 0)
					{
						lock (_trackerLock)
						{
							if (_activeEffects.TryGetValue(use.EffectId, out BuffEffectState state) && state != null)
							{
								if (state.AblativeReduction > 0)
								{
									state.AblativeReduction = Math.Max(0, state.AblativeReduction - Math.Max(0, use.DamageAmount));
								}
								if (state.AblativeResistance > 0)
								{
									state.AblativeResistance = Math.Max(0, state.AblativeResistance - Math.Max(0, use.DamageAmount));
								}
							}
						}
					}
				}
				catch (Exception ex)
				{
					_log("BuffManager: OnEffectAblativeUse error " + ex.Message);
				}
				return Task.CompletedTask;
			});
			// The effect dialog carries both the effect DID and its spell DID.
			// That is a second way to learn a spell -> effect pair.
			eventProvider.OnEffectDialog.AddHandler(delegate(IEffectDialog dialog)
			{
				try
				{
					if (dialog != null && dialog.EffectDid != 0 && dialog.EffectSpellDid != 0)
					{
						uint spellDid = (uint)dialog.EffectSpellDid;
						uint effectDid = (uint)dialog.EffectDid;
						bool known = _gameCache != null && _gameCache.GetCachedEffectDid(spellDid) != 0u;
						if (!known)
						{
							LearnEffectDid(spellDid, effectDid);
						}
						lock (_trackerLock)
						{
							if (_activeEffects.TryGetValue(dialog.EffectId, out BuffEffectState state) && state != null && state.SpellDid == 0u)
							{
								state.SpellDid = spellDid;
							}
						}
					}
				}
				catch (Exception ex)
				{
					_log("BuffManager: OnEffectDialog error " + ex.Message);
				}
				return Task.CompletedTask;
			});
		}
	}

	private IPropertyCollection GetEffectProps(int effectDid)
	{
		if (effectDid == 0 || _propertyMaster == null)
		{
			return null;
		}
		try
		{
			return _propertyMaster.GetPropertyCollection((uint)effectDid);
		}
		catch
		{
			return null;
		}
	}

	private static uint ReadUIntProperty(IProperty property)
	{
		if (property is IUInt32Property u && u.UInt32Value.HasValue)
		{
			return u.UInt32Value.Value;
		}
		if (property is IInt32Property i && i.Int32Value.HasValue)
		{
			return (uint)i.Int32Value.Value;
		}
		if (property is IByteProperty b)
		{
			return b.ByteValue;
		}
		return 0u;
	}

	// Records the effect's spell DID (Effect_SpellDID), display name and
	// harmful flag, once per effect. This is what links a hotbar spell
	// (ReferenceDid) to the effect it puts on the character.
	private void FillEffectInfo(BuffEffectState state, IReadOnlyList<IProperty> properties)
	{
		if (state == null)
		{
			return;
		}
		uint spellDid = 0u;
		bool harmful = false;
		bool hasHarmful = false;
		if (properties != null)
		{
			foreach (IProperty property in properties)
			{
				if (property == null)
				{
					continue;
				}
				if (property.PropertyId == PropEffectSpellDid)
				{
					spellDid = ReadUIntProperty(property);
				}
				else if (property.PropertyId == PropEffectHarmful)
				{
					harmful = ReadUIntProperty(property) != 0;
					hasHarmful = true;
				}
			}
		}
		EffectTemplateInfo info = GetEffectTemplateInfo(state.EffectDid);
		if (info != null)
		{
			if (spellDid == 0u)
			{
				spellDid = info.SpellDid;
			}
			if (!hasHarmful)
			{
				harmful = info.Harmful;
			}
			if (string.IsNullOrEmpty(state.Name))
			{
				state.Name = info.Name;
			}
		}
		if (spellDid != 0u)
		{
			state.SpellDid = spellDid;
		}
		state.IsHarmful = harmful;
		state.InfoFilled = true;
	}

	// Template data (spell DID, name, harmful flag) never changes, so it is
	// looked up once per EffectDid and cached for every later express.
	private EffectTemplateInfo GetEffectTemplateInfo(int effectDid)
	{
		if (effectDid == 0)
		{
			return null;
		}
		if (_effectTemplateCache.TryGetValue(effectDid, out EffectTemplateInfo cached))
		{
			return cached;
		}
		IPropertyCollection effectProps = GetEffectProps(effectDid);
		if (effectProps == null)
		{
			return null;
		}
		EffectTemplateInfo info = new EffectTemplateInfo
		{
			SpellDid = ReadUIntProperty(effectProps.GetProperty(PropEffectSpellDid)),
			Harmful = ReadUIntProperty(effectProps.GetProperty(PropEffectHarmful)) != 0,
			Name = RotationHelperPlugin.ExtractTextFromProps(effectProps, (uint)effectDid, _propertyMaster)
		};
		if (info.SpellDid == 0u)
		{
			info.SpellDid = ScanPropsForSpellDid(effectProps);
		}
		if (info.SpellDid != 0u || !string.IsNullOrEmpty(info.Name) || info.Harmful)
		{
			_effectTemplateCache[effectDid] = info;
		}
		return info;
	}

	// Fallback for effects that do not fill Effect_SpellDID directly: the
	// spell DID can sit in an array entry of the effect template.
	private static uint ScanPropsForSpellDid(IPropertyCollection effectProps)
	{
		try
		{
			foreach (IProperty property in effectProps.Properties)
			{
				if (!(property is IArrayProperty array))
				{
					continue;
				}
				foreach (IProperty entry in array.Properties)
				{
					if (!(entry is IPropertyCollection entryProps))
					{
						continue;
					}
					foreach (IProperty ep in entryProps.Properties)
					{
						uint value = ReadUIntProperty(ep);
						if (value > 1879048192u && value < 1895825407u)
						{
							return value;
						}
					}
				}
			}
		}
		catch
		{
		}
		return 0u;
	}

	private void RememberSpellDid(BuffEffectState state)
	{
		if (state == null || state.SpellDid == 0u || state.EffectDid == 0 || _gameCache == null)
		{
			return;
		}
		if (_gameCache.GetCachedEffectDid(state.SpellDid) != 0u)
		{
			return;
		}
		_gameCache.CacheEffectDid(state.SpellDid, (uint)state.EffectDid);
		try { OnEffectDidCaptured?.Invoke(state.SpellDid, (uint)state.EffectDid); } catch { }
		string label = string.IsNullOrEmpty(state.Name) ? "?" : state.Name;
		_log($"Effect DID captured: spell 0x{state.SpellDid:X8} ({label}) → effect 0x{state.EffectDid:X8}");
	}

	// Stores a spell -> effect pair found by effect name. Skips when a pair is
	// already known, so a good DID pair is never overwritten by a name match.
	private void LearnEffectDid(uint spellDid, uint effectDid)
	{
		if (spellDid == 0u || effectDid == 0u || _gameCache == null)
		{
			return;
		}
		if (_gameCache.GetCachedEffectDid(spellDid) != 0u)
		{
			return;
		}
		_gameCache.CacheEffectDid(spellDid, effectDid);
		try { OnEffectDidCaptured?.Invoke(spellDid, effectDid); } catch { }
		_log($"Effect DID learned by name: spell 0x{spellDid:X8} → effect 0x{effectDid:X8}");
	}

	private static string CleanEffectName(string name)
	{
		if (string.IsNullOrEmpty(name))
		{
			return "";
		}
		string text = name.Trim();
		if (text.StartsWith("Spell: ", StringComparison.OrdinalIgnoreCase))
		{
			text = text.Substring(7).Trim();
		}
		return text;
	}

	private static bool EffectNameMatches(string effectName, string abilityName)
	{
		string text = CleanEffectName(effectName);
		string text2 = CleanEffectName(abilityName);
		if (text.Length == 0 || text2.Length == 0)
		{
			return false;
		}
		if (string.Equals(text, text2, StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}
		return string.Equals(RotationHelperPlugin.SimplifyName(text), RotationHelperPlugin.SimplifyName(text2), StringComparison.OrdinalIgnoreCase);
	}

	public void LoadProfile()
	{
		try
		{
			string profilePath = GetProfilePath();
			if (File.Exists(profilePath))
			{
				string json = File.ReadAllText(profilePath);
				BuffProfile buffProfile = JsonSerializer.Deserialize<BuffProfile>(json);
				if (buffProfile != null)
				{
					Profile = buffProfile;
					_log($"BuffManager: loaded profile ({Profile.AutoBuffs.Count} auto buffs, {Profile.ToggledStances.Count} stances)");
				}
			}
		}
		catch (Exception ex)
		{
			_log("BuffManager: load error " + ex.Message);
		}
	}

	public void SaveProfile()
	{
		try
		{
			string profilePath = GetProfilePath();
			string directoryName = Path.GetDirectoryName(profilePath);
			if (!string.IsNullOrEmpty(directoryName) && !Directory.Exists(directoryName))
			{
				Directory.CreateDirectory(directoryName);
			}
			string contents = JsonSerializer.Serialize(Profile, new JsonSerializerOptions
			{
				WriteIndented = true
			});
			RotationHelperPlugin.WriteAllTextAtomic(profilePath, contents);
		}
		catch (Exception ex)
		{
			_log("BuffManager: save error " + ex.Message);
		}
	}

	private string GetProfilePath()
	{
		return Path.Combine(_configDir, "buffs.json");
	}

	public void MaintenanceTick()
	{
		if (_disposed || Interlocked.CompareExchange(ref _tickRunning, 1, 0) != 0)
		{
			return;
		}
		// guard acquired by Interlocked.CompareExchange above
		try
		{
			SyncFromStore(force: true);
			DateTime utcNow = DateTime.UtcNow;
			int num = Volatile.Read(in _zoneChangeCount);
			if (num != _lastZoneChangeCount)
			{
				_lastZoneChangeCount = num;
				_stancesInitialized = false;
				_log("BuffManager: zone change detected, resetting stance state");
			}
			if (_progressActive)
			{
				return;
			}
			bool flag = DisableInPublicAreas && IsInPublicArea();
			if (_stancesInitialized || flag)
			{
				return;
			}
			foreach (ToggledStanceConfig toggledStance in Profile.ToggledStances)
			{
				if (toggledStance.Enabled && (toggledStance.ActionDid == 0 || !_lastFired.TryGetValue(toggledStance.PropertyDid, out var value) || !((utcNow - value).TotalSeconds < 5.0)) && !IsStanceActive(toggledStance))
				{
					ActivateStance(toggledStance);
				}
			}
			_stancesInitialized = true;
		}
		catch (Exception ex)
		{
			_log("BuffManager: tick error " + ex.Message);
		}
		finally
		{
			Interlocked.Exchange(ref _tickRunning, 0);
		}
	}

	private bool IsInPublicArea()
	{
		try
		{
			bool? flag = _gameDataProvider?.InTownAsync().GetAwaiter().GetResult();
			if (flag.HasValue)
			{
				return flag.Value;
			}
			IEntity entity = _currentEntity;
			int result;
			if (entity != null)
			{
				ILocation location = entity.Location;
				result = ((location != null && !location.Indoors) ? 1 : 0);
			}
			else
			{
				result = 0;
			}
			return (byte)result != 0;
		}
		catch
		{
			return false;
		}
	}

	public bool IsEffectActiveByDid(uint effectDid)
	{
		if (effectDid == 0)
		{
			return false;
		}
		return GetEffectRemaining(effectDid, effectDid, null).IsActive;
	}

	private static bool MatchesEffectDidList(IReadOnlyList<uint> list, uint effectDid)
	{
		if (list == null || effectDid == 0)
		{
			return false;
		}
		for (int i = 0; i < list.Count; i++)
		{
			if (list[i] == effectDid)
			{
				return true;
			}
		}
		return false;
	}

	// True when the tracked effects hold this spell or effect DID (or a captured effect DID).
	public bool IsEffectActive(uint spellDid, string abilityName, IReadOnlyList<uint> extraEffectDids = null)
	{
		return GetEffectRemaining(spellDid, 0u, abilityName, extraEffectDids).IsActive;
	}

	// The one lookup used by every buff/effect check. Matches the tracker by
	// effect DID, then by spell DID (Effect_SpellDID), then by the captured
	// action->effect mapping, then by the ability's captured effect DID list.
	// Last: a name match for effects whose template has no Effect_SpellDID.
	// That match is used once to learn the effect DID and is saved, so later
	// checks match by effect DID only.
	public BuffRemaining GetEffectRemaining(uint spellDid, uint effectDid, string name, IReadOnlyList<uint> extraEffectDids = null)
	{
		try
		{
			SyncFromStore();
			uint cachedEffectDid = 0;
			if (spellDid != 0 && _gameCache != null)
			{
				cachedEffectDid = _gameCache.GetCachedEffectDid(spellDid);
			}
			DateTime utcNow = DateTime.UtcNow;
			BuffRemaining best = null;
			lock (_trackerLock)
			{
				foreach (BuffEffectState state in _activeEffects.Values)
				{
					bool match = (effectDid != 0 && (uint)state.EffectDid == effectDid)
						|| (spellDid != 0 && ((uint)state.EffectDid == spellDid || state.SpellDid == spellDid))
						|| (cachedEffectDid != 0 && (uint)state.EffectDid == cachedEffectDid)
						|| MatchesEffectDidList(extraEffectDids, (uint)state.EffectDid);
					if (!match && !string.IsNullOrEmpty(name) && !state.IsHarmful)
					{
						// Some effect templates (for example Ram's Might) have no
						// Effect_SpellDID, so the spell can never link to its effect by
						// DID. Accept one name match, then save the spell -> effect
						// pair so all later checks match by effect DID.
						match = EffectNameMatches(state.Name, name);
						if (match && spellDid != 0 && (state.SpellDid == 0u || state.SpellDid == spellDid))
						{
							LearnEffectDid(spellDid, (uint)state.EffectDid);
						}
					}
					if (!match)
					{
						continue;
					}
					int remaining = RemainingSecondsFor(state, utcNow);
					if (remaining <= 0)
					{
						continue;
					}
					if (best == null || remaining > best.RemainingSeconds)
					{
						best = new BuffRemaining
						{
							IsActive = true,
							RemainingSeconds = remaining,
							StackSize = Math.Max(1, state.StackSize),
							AblativeReduction = Math.Max(0, state.AblativeReduction),
							AblativeResistance = Math.Max(0, state.AblativeResistance)
						};
					}
				}
			}
			return best ?? new BuffRemaining
			{
				IsActive = false,
				RemainingSeconds = 0
			};
		}
		catch
		{
			return new BuffRemaining
			{
				IsActive = false,
				RemainingSeconds = 0
			};
		}
	}

	public bool IsBuffActive(AutoBuffConfig buff)
	{
		return GetBuffRemaining(buff).IsActive;
	}

	public BuffRemaining GetBuffRemaining(AutoBuffConfig buff)
	{
		if (buff == null)
		{
			return new BuffRemaining
			{
				IsActive = false
			};
		}
		return GetEffectRemaining(buff.ActionDid, buff.EffectDid ?? 0u, buff.Name);
	}

	// Learns the real duration of an effect from the tracker (used for buff
	// timers instead of guessing or waiting for the effect to expire).
	public bool TryGetDuration(uint spellOrEffectDid, out float durationSeconds, out DateTime startedUtc)
	{
		durationSeconds = 0f;
		startedUtc = DateTime.MinValue;
		if (spellOrEffectDid == 0)
		{
			return false;
		}
		SyncFromStore();
		DateTime utcNow = DateTime.UtcNow;
		lock (_trackerLock)
		{
			foreach (BuffEffectState state in _activeEffects.Values)
			{
				if ((uint)state.EffectDid != spellOrEffectDid && state.SpellDid != spellOrEffectDid)
				{
					continue;
				}
				float original = (state.OriginalDuration > 0f) ? state.OriginalDuration : 0f;
				if (original <= 0f)
				{
					continue;
				}
				int remaining = RemainingSecondsFor(state, utcNow);
				if (remaining <= 0 || remaining == int.MaxValue)
				{
					continue;
				}
				durationSeconds = original;
				startedUtc = utcNow.AddSeconds(-Math.Max(0.0, (double)original - remaining));
				return true;
			}
		}
		return false;
	}

	private BuffEffectState CreateFromStore(IActiveEffect effect, DateTime now)
	{
		float duration = (effect.Duration.HasValue && effect.Duration.Value > 0f) ? effect.Duration.Value : -1f;
		BuffEffectState state = new BuffEffectState
		{
			EffectId = effect.EffectId,
			EffectDid = effect.EffectDid,
			Duration = duration,
			OriginalDuration = duration,
			IsPaused = effect.IsPaused,
			ApplicationTimeUtc = now,
			LastUpdateUtc = now,
			ExpirationUtc = (duration == -1f) ? null : Dh5Compat.EffectExpiration(effect),
			StackSize = Math.Max(1, effect.StackSize ?? 1),
			AblativeReduction = effect.AblativeReduction,
			AblativeResistance = effect.AblativeResistance
		};
		FillEffectInfo(state, effect.Properties);
		return state;
	}

	private IActiveEffect FindInStore(int effectId)
	{
		try
		{
			IReadOnlyDictionary<int, IActiveEffect> store = _gameDataProvider?.GetActiveEffects();
			if (store != null && store.TryGetValue(effectId, out IActiveEffect effect))
			{
				return effect;
			}
		}
		catch
		{
		}
		return null;
	}

	private static int RemainingSecondsFor(BuffEffectState state, DateTime now)
	{
		if (state == null)
		{
			return 0;
		}
		if (state.Duration == -1f)
		{
			return int.MaxValue;
		}
		if (state.HasDurationUpdate)
		{
			if (state.IsPaused)
			{
				return (int)Math.Max(0f, state.Duration);
			}
			double elapsed = (now - state.LastUpdateUtc).TotalSeconds;
			return (int)Math.Max(0.0, (double)state.Duration - elapsed);
		}
		if (state.ExpirationUtc.HasValue)
		{
			return (int)Math.Max(0.0, (state.ExpirationUtc.Value - now).TotalSeconds);
		}
		if (state.Duration > 0f)
		{
			if (state.IsPaused)
			{
				return (int)state.Duration;
			}
			double elapsed2 = (now - state.LastUpdateUtc).TotalSeconds;
			return (int)Math.Max(0.0, (double)state.Duration - elapsed2);
		}
		return 0;
	}

	// Reconciles the tracker with the game's active-effect store (current
	// character only). The store feeds the same data as the effect events, so
	// it fills gaps after a reload and drops effects the game no longer lists.
	// Remaining time from OnEffectUpdateDuration wins over the store's
	// Expiration, which is based on the original duration.
	private void SyncFromStore(bool force = false)
	{
		DateTime utcNow = DateTime.UtcNow;
		if (!force && (utcNow - _lastStoreSyncUtc).TotalMilliseconds < 250.0)
		{
			return;
		}
		_lastStoreSyncUtc = utcNow;
		IReadOnlyDictionary<int, IActiveEffect> store;
		try
		{
			store = _gameDataProvider?.GetActiveEffects();
		}
		catch
		{
			return;
		}
		if (store == null)
		{
			return;
		}
		lock (_trackerLock)
		{
			HashSet<int> seen = new HashSet<int>();
			foreach (KeyValuePair<int, IActiveEffect> item in store)
			{
				IActiveEffect effect = item.Value;
				if (effect == null)
				{
					continue;
				}
				int id = (item.Key != 0) ? item.Key : effect.EffectId;
				if (id == 0)
				{
					continue;
				}
				seen.Add(id);
				if (_activeEffects.TryGetValue(id, out BuffEffectState state))
				{
					if (state.EffectDid == 0)
					{
						state.EffectDid = effect.EffectDid;
					}
					state.StackSize = Math.Max(1, effect.StackSize ?? 1);
					state.AblativeReduction = effect.AblativeReduction;
					state.AblativeResistance = effect.AblativeResistance;
					if (!state.InfoFilled)
					{
						FillEffectInfo(state, effect.Properties);
					}
					if (!state.HasDurationUpdate)
					{
						float duration = (effect.Duration.HasValue && effect.Duration.Value > 0f) ? effect.Duration.Value : -1f;
						state.Duration = duration;
						state.OriginalDuration = duration;
						state.IsPaused = effect.IsPaused;
						state.ExpirationUtc = (duration == -1f) ? null : Dh5Compat.EffectExpiration(effect);
						state.LastUpdateUtc = utcNow;
					}
				}
				else
				{
					state = CreateFromStore(effect, utcNow);
					_activeEffects[id] = state;
				}
				RememberSpellDid(state);
			}
			foreach (int key in _activeEffects.Keys.ToList())
			{
				if (!seen.Contains(key))
				{
					_activeEffects.TryRemove(key, out var _);
				}
			}
		}
	}



	public bool IsStanceActive(ToggledStanceConfig stance)
	{
		if (stance.PropertyDid == 0)
		{
			return false;
		}
		try
		{
			IEntity entity = _currentEntity;
			if (entity == null)
			{
				return false;
			}
			IProperty property = entity.GetProperty(stance.PropertyDid);
			if (property == null)
			{
				return false;
			}
			string text = Convert.ToString(property.Value);
			if (string.IsNullOrEmpty(stance.ExpectedValue))
			{
				return !string.IsNullOrEmpty(text);
			}
			return string.Equals(text, stance.ExpectedValue, StringComparison.OrdinalIgnoreCase);
		}
		catch
		{
			return false;
		}
	}

	private void ActivateStance(ToggledStanceConfig stance)
	{
		if (stance.CommandValue == 0 && stance.ActionDid == 0)
		{
			return;
		}
		try
		{
			if (stance.CommandValue != 0)
			{
				_gameDataProvider?.SendInput(stance.CommandValue);
				_lastFired[stance.PropertyDid] = DateTime.UtcNow;
				_log("BuffManager: activated stance [" + stance.Name + "]");
			}
			else
			{
				_log("BuffManager: cannot activate stance [" + stance.Name + "] — no command value");
			}
		}
		catch (Exception ex)
		{
			_log("BuffManager: activate stance error [" + stance.Name + "]: " + ex.Message);
		}
	}

	public void ForceRefreshStances()
	{
		_stancesInitialized = false;
		_log("BuffManager: forced stance refresh on next tick");
	}

	public void ResetZoneState()
	{
		_stancesInitialized = false;
		Interlocked.Increment(ref _zoneChangeCount);
	}

	public List<AutoBuffStatus> GetAutoBuffStatuses()
	{
		List<AutoBuffStatus> list = new List<AutoBuffStatus>();
		foreach (AutoBuffConfig autoBuff in Profile.AutoBuffs)
		{
			BuffRemaining buffRemaining = GetBuffRemaining(autoBuff);
			string state = (buffRemaining.IsActive ? ((buffRemaining.RemainingSeconds >= autoBuff.RecastThresholdSeconds) ? $"Active ({buffRemaining.RemainingSeconds}s)" : $"Expiring ({buffRemaining.RemainingSeconds}s)") : "Missing");
			_lastFired.TryGetValue(autoBuff.ActionDid, out var value);
			list.Add(new AutoBuffStatus
			{
				Config = autoBuff,
				IsActive = buffRemaining.IsActive,
				RemainingSeconds = buffRemaining.RemainingSeconds,
				State = state,
				LastFired = value
			});
		}
		return list;
	}

	public List<StanceStatus> GetStanceStatuses()
	{
		List<StanceStatus> list = new List<StanceStatus>();
		foreach (ToggledStanceConfig toggledStance in Profile.ToggledStances)
		{
			bool isActive = IsStanceActive(toggledStance);
			string currentValue = "";
			try
			{
				IEntity entity = _currentEntity;
				if (entity != null && toggledStance.PropertyDid != 0)
				{
					currentValue = entity.GetProperty(toggledStance.PropertyDid)?.Value?.ToString() ?? "(null)";
				}
			}
			catch
			{
				currentValue = "(error)";
			}
			list.Add(new StanceStatus
			{
				Config = toggledStance,
				IsActive = isActive,
				CurrentValue = currentValue,
				FiredThisZone = _stancesInitialized
			});
		}
		return list;
	}
}
public class BuffProfile
{
	public List<AutoBuffConfig> AutoBuffs { get; set; } = new List<AutoBuffConfig>();

	public List<ToggledStanceConfig> ToggledStances { get; set; } = new List<ToggledStanceConfig>();
}
public class BuffRemaining
{
	public bool IsActive { get; set; }

	public int RemainingSeconds { get; set; }

	// Live values from the game. StackSize 1 and ablative 0 mean "not reported".
	public int StackSize { get; set; } = 1;

	public int AblativeReduction { get; set; }

	public int AblativeResistance { get; set; }
}
public class BuffEffectState
{
	public int EffectId { get; set; }

	public int EffectDid { get; set; }

	// Spell/action DID from Effect_SpellDID. Links a hotbar spell to this effect.
	public uint SpellDid { get; set; }

	public string Name { get; set; }

	public bool IsHarmful { get; set; }

	// Remaining seconds at LastUpdateUtc while HasDurationUpdate is set;
	// otherwise the original duration (-1 = permanent, no timer).
	public float Duration { get; set; }

	public float OriginalDuration { get; set; }

	public bool HasDurationUpdate { get; set; }

	public DateTime? ExpirationUtc { get; set; }

	public bool IsPaused { get; set; }

	// Stack count and ablative points (from IActiveEffect / IEffectExpress).
	public int StackSize { get; set; } = 1;

	public int AblativeReduction { get; set; }

	public int AblativeResistance { get; set; }

	public bool InfoFilled { get; set; }

	public DateTime ApplicationTimeUtc { get; set; }

	public DateTime LastUpdateUtc { get; set; }
}
public class GameDataCache : IDisposable
{
	private readonly HttpClient _http;

	private readonly ConcurrentDictionary<uint, string> _didToName = new ConcurrentDictionary<uint, string>();

	private readonly ConcurrentDictionary<string, List<uint>> _nameToDids = new ConcurrentDictionary<string, List<uint>>(StringComparer.OrdinalIgnoreCase);

	private readonly ConcurrentDictionary<uint, uint> _actionToEffectDid = new ConcurrentDictionary<uint, uint>();

	public GameDataCache(string baseUrl = "http://localhost:5138")
	{
		_http = new HttpClient
		{
			BaseAddress = new Uri(baseUrl),
			Timeout = TimeSpan.FromSeconds(3.0)
		};
	}

	public void Dispose()
	{
		_http.Dispose();
	}

	public string GetCachedName(uint did)
	{
		_didToName.TryGetValue(did, out var value);
		return value;
	}

	public uint GetCachedEffectDid(uint actionDid)
	{
		_actionToEffectDid.TryGetValue(actionDid, out var value);
		return value;
	}

	public void CacheEffectDid(uint actionDid, uint effectDid)
	{
		_actionToEffectDid[actionDid] = effectDid;
	}

	public async Task<string> FetchNameAsync(uint did)
	{
		if (_didToName.TryGetValue(did, out var name))
		{
			return name;
		}
		try
		{
			HttpResponseMessage resp = await _http.GetAsync($"/DbProperties/0x{did:X8}");
			if (!resp.IsSuccessStatusCode)
			{
				return null;
			}
			using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
			if (doc.RootElement.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
			{
				name = nameProp.GetString();
				if (!string.IsNullOrEmpty(name))
				{
					_didToName[did] = name;
					return name;
				}
			}
		}
		catch
		{
		}
		return null;
	}

	public async Task<List<uint>> FetchDidsByNameAsync(string name)
	{
		if (string.IsNullOrEmpty(name))
		{
			return new List<uint>();
		}
		if (_nameToDids.TryGetValue(name, out var cached))
		{
			return cached;
		}
		try
		{
			HttpResponseMessage resp = await _http.GetAsync("/DbProperties/IdsForName?name=" + Uri.EscapeDataString(name));
			if (!resp.IsSuccessStatusCode)
			{
				return new List<uint>();
			}
			List<int> ids = JsonSerializer.Deserialize<List<int>>(await resp.Content.ReadAsStringAsync());
			List<uint> result = new List<uint>();
			if (ids != null)
			{
				foreach (int id in ids)
				{
					if (id > 0)
					{
						result.Add((uint)id);
					}
				}
			}
			_nameToDids[name] = result;
			return result;
		}
		catch
		{
			return new List<uint>();
		}
	}

	public async Task<List<SearchResult>> SearchByNameAsync(string name, int maxResults = 5)
	{
		try
		{
			var req = new SearchRequest { Words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries), MaxResults = maxResults };
			var json = JsonSerializer.Serialize(req);
			var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
			var resp = await _http.PostAsync("/DbProperties/Search", content).ConfigureAwait(false);
			if (!resp.IsSuccessStatusCode) return new List<SearchResult>();
			return JsonSerializer.Deserialize<List<SearchResult>>(await resp.Content.ReadAsStringAsync().ConfigureAwait(false)) ?? new List<SearchResult>();
		}
		catch { return new List<SearchResult>(); }
	}

	public async Task<SearchResult> SearchBestMatchAsync(string name)
	{
		var results = await SearchByNameAsync(name, 5).ConfigureAwait(false);
		foreach (var r in results.OrderByDescending(x => x.Score))
			if (string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))
				return r;
		return results.FirstOrDefault();
	}

	public async Task<bool> CheckAliveAsync()
	{
		try
		{
			return (await _http.GetAsync("/Cache/Metadata")).IsSuccessStatusCode;
		}
		catch
		{
			return false;
		}
	}
}
public class SearchRequest
{
	public string[] Words { get; set; }
	public int MaxResults { get; set; } = 5;
}
public class SearchResult
{
	public int Id { get; set; }
	public string Name { get; set; }
	public double Score { get; set; }
}
public class HotbarAbility
{
	public string Name { get; set; }

	public int BarId { get; set; }

	public int SlotId { get; set; }

	public uint CommandValue { get; set; }

	public uint ReferenceDid { get; set; }

	public int Index { get; set; }

	public long CooldownMs { get; set; } = 0L;

	public long BuffDurationMs { get; set; } = 0L;

	public uint CooldownTimerDid1 { get; set; }

	public uint CooldownTimerDid2 { get; set; }

	public uint CooldownTimerDid3 { get; set; }

	public int School { get; set; } = 0;

	public int SPCost { get; set; } = 0;

	public uint ActionIcon { get; set; } = 0;

	public string ApiTargetType { get; set; } = "";

	public bool? ApiIsHarmful { get; set; }

	public string Display
	{
		get
		{
			string value = $" [Bar {BarId + 1}, Slot {SlotId + 1}]";
			string value2 = ((CooldownMs > 0) ? $" CD:{(double)CooldownMs / 1000.0:F0}s" : "");
			string value3 = ((BuffDurationMs <= 0) ? "" : ((BuffDurationMs >= 60000) ? $" Dur:{BuffDurationMs / 60000}min" : $" Dur:{BuffDurationMs / 1000}s"));
			string value4 = ((!string.IsNullOrEmpty(ApiTargetType)) ? (" [" + ApiTargetType + "]") : "");
			return $"{Name}{value2}{value3}{value4}{value}";
		}
	}
}
public struct HudToggleState
{
	public string Name;

	public bool Active;
}

// DH5-PORT: ImGui-based HUD (replaces HudOverlayForm / WinForms)
// Shows a short help text when the mouse stays on a control for a moment.
internal static class UiHelp
{
	private const float TooltipDelaySeconds = 0.8f;
	private static uint _hoverId;
	private static double _hoverStart;
	private static int _hoverFrame = -1;

	internal static void Tooltip(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return;
		}
		if (!ImGuiNET.ImGui.IsItemHovered(ImGuiNET.ImGuiHoveredFlags.AllowWhenDisabled))
		{
			return;
		}
		uint id = ImGuiNET.ImGui.GetItemID();
		int frame = ImGuiNET.ImGui.GetFrameCount();
		double now = ImGuiNET.ImGui.GetTime();
		if (id != _hoverId || frame != _hoverFrame + 1)
		{
			_hoverId = id;
			_hoverStart = now;
			_hoverFrame = frame;
			return;
		}
		_hoverFrame = frame;
		if (now - _hoverStart >= (double)TooltipDelaySeconds)
		{
			ImGuiNET.ImGui.SetTooltip(text);
		}
	}
}

public class HudImGui
{
	private readonly RotationHelperPlugin _plugin;

	public HudImGui(RotationHelperPlugin plugin)
	{
		_plugin = plugin;
	}

	public void Render()
	{
		RotationConfig config = _plugin._config;
		if (config == null || !config.HudEnabled)
		{
			return;
		}
		// (debug file trace removed: was writing hudtrace.log every frame)
		ImGuiNET.ImGui.SetNextWindowPos(new System.Numerics.Vector2(config.HudX, config.HudY), ImGuiNET.ImGuiCond.FirstUseEver);
		ImGuiNET.ImGui.SetNextWindowBgAlpha(0.65f);
		ImGuiNET.ImGui.SetNextWindowSizeConstraints(new System.Numerics.Vector2(230f, 40f), new System.Numerics.Vector2(400f, 600f));
		ImGuiNET.ImGui.Begin($"Rotation Helper HUD##{RotationHelperPlugin.PluginGuid}", ImGuiNET.ImGuiWindowFlags.AlwaysAutoResize | ImGuiNET.ImGuiWindowFlags.NoCollapse);
		config.HudX = (int)ImGuiNET.ImGui.GetWindowPos().X;
		config.HudY = (int)ImGuiNET.ImGui.GetWindowPos().Y;
		if (config.HudShowPaused && _plugin.IsPaused)
		{
			ImGuiNET.ImGui.TextColored(new System.Numerics.Vector4(1f, 0.4f, 0.4f, 1f), "PAUSED");
			ImGuiNET.ImGui.Separator();
		}
		if (config.HudShowModeButtons)
		{
			RenderModeButtons();
		}
		if (config.HudShowTarget)
		{
			RenderTarget();
		}
		if (config.HudShowToggles)
		{
			RenderToggles();
		}
		if (config.HudShowCooldowns)
		{
			RenderCooldowns();
		}
		if (config.HudShowBuffs)
		{
			RenderBuffs();
		}
		ImGuiNET.ImGui.End();
	}

	private void RenderModeButtons()
	{
		bool nuke = _plugin.IsNukeMode;
		RenderModeButton("Nuke Mode", nuke, true);
		ImGuiNET.ImGui.SameLine();
		RenderModeButton("Casual Mode", nuke, false);
	}

	private void RenderModeButton(string label, bool isNukeMode, bool isNukeButton)
	{
		bool active = isNukeMode == isNukeButton;
		System.Numerics.Vector4 idle = new System.Numerics.Vector4(0.20f, 0.20f, 0.24f, 1f);
		System.Numerics.Vector4 glow = isNukeButton ? new System.Numerics.Vector4(0.80f, 0.26f, 0.16f, 1f) : new System.Numerics.Vector4(0.16f, 0.45f, 0.80f, 1f);
		System.Numerics.Vector4 hover = isNukeButton ? new System.Numerics.Vector4(0.90f, 0.36f, 0.26f, 1f) : new System.Numerics.Vector4(0.26f, 0.55f, 0.90f, 1f);
		System.Numerics.Vector4 edge = isNukeButton ? new System.Numerics.Vector4(1f, 0.55f, 0.35f, 1f) : new System.Numerics.Vector4(0.45f, 0.75f, 1f, 1f);
		ImGuiNET.ImGui.PushStyleColor(ImGuiNET.ImGuiCol.Button, active ? glow : idle);
		ImGuiNET.ImGui.PushStyleColor(ImGuiNET.ImGuiCol.ButtonHovered, active ? hover : new System.Numerics.Vector4(0.30f, 0.30f, 0.34f, 1f));
		ImGuiNET.ImGui.PushStyleColor(ImGuiNET.ImGuiCol.ButtonActive, hover);
		ImGuiNET.ImGui.PushStyleColor(ImGuiNET.ImGuiCol.Text, active ? new System.Numerics.Vector4(1f, 1f, 1f, 1f) : new System.Numerics.Vector4(0.72f, 0.72f, 0.72f, 1f));
		ImGuiNET.ImGui.Button(label);
		bool clicked = ImGuiNET.ImGui.IsItemClicked();
		UiHelp.Tooltip(isNukeButton ? "Nuke Mode: switch the live rotation to the Nuke list (for burst fights)." : "Casual Mode: switch the live rotation to the Casual list (normal fights).");
		System.Numerics.Vector2 min = ImGuiNET.ImGui.GetItemRectMin();
		System.Numerics.Vector2 max = ImGuiNET.ImGui.GetItemRectMax();
		ImGuiNET.ImGui.PopStyleColor(4);
		if (active)
		{
			uint haloColor = ImGuiNET.ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(edge.X, edge.Y, edge.Z, 0.30f));
			uint rimColor = ImGuiNET.ImGui.ColorConvertFloat4ToU32(edge);
			ImGuiNET.ImGui.GetWindowDrawList().AddRect(min - new System.Numerics.Vector2(3f, 3f), max + new System.Numerics.Vector2(3f, 3f), haloColor, 4f, 3f);
			ImGuiNET.ImGui.GetWindowDrawList().AddRect(min, max, rimColor, 2f, 2f);
		}
		else
		{
			ImGuiNET.ImGui.GetWindowDrawList().AddRect(min, max, ImGuiNET.ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(0.35f, 0.35f, 0.40f, 1f)), 2f, 1f);
		}
		if (clicked)
		{
			_plugin.SetRotationMode(isNukeButton ? "Nuke" : "Casual");
		}
	}

	private void RenderTarget()
	{
		IEntity selectedObject = _plugin._selectedObject;
		IEntity currentEntity = _plugin._currentEntity;
		if (selectedObject != null && currentEntity != null && selectedObject.InstanceId != 0 && selectedObject.InstanceId != currentEntity.InstanceId)
		{
			double? distance = _plugin.GetDistanceToTarget();
			string text = distance.HasValue ? $"{distance.Value:F1}u" : "--";
			string held = _plugin.SelectedTargetBlocked ? " — blocked, not attacking" : "";
			ImGuiNET.ImGui.Text($"Target: {selectedObject.Name ?? "Unknown"} ({text}){held}");
		}
		else
		{
			ImGuiNET.ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f), "Target: none");
		}
	}

	private void RenderToggles()
	{
		HudToggleState[] toggleStates = _plugin.GetToggleHudStates();
		if (toggleStates == null || toggleStates.Length == 0)
		{
			return;
		}
		ImGuiNET.ImGui.Separator();
		HudToggleState[] array = toggleStates;
		foreach (HudToggleState toggleState in array)
		{
			System.Numerics.Vector4 color = toggleState.Active ? new System.Numerics.Vector4(0.4f, 0.86f, 0.4f, 1f) : new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f);
			ImGuiNET.ImGui.TextColored(color, $"{(toggleState.Active ? "[ON] " : "[--] ")}{toggleState.Name}");
		}
	}

	private void RenderCooldowns()
	{
		var rotationEntries = new System.Collections.Generic.List<(RotationAbility Ability, long RemainingMs)>();
		foreach (RotationAbility item in _plugin.ActiveRotation)
		{
			// Only show abilities that are really on cooldown (this ability's own
			// game timer or its own recast time after a cast). The shared cast
			// spacing is not a cooldown and must not show here.
			long remainingCooldownMs = _plugin.GetDisplayCooldownMs(item);
			if (remainingCooldownMs > 0)
			{
				rotationEntries.Add((item, remainingCooldownMs));
			}
		}
		var limited = new System.Collections.Generic.List<RotationAbility>();
		var shown = new System.Collections.Generic.HashSet<RotationAbility>();
		foreach (RotationAbility item in _plugin.ActiveRotation)
		{
			if (item != null && item.UsesPerRest > 0)
			{
				limited.Add(item);
			}
		}
		if (rotationEntries.Count == 0 && limited.Count == 0)
		{
			return;
		}
		ImGuiNET.ImGui.TextColored(new System.Numerics.Vector4(0.55f, 0.75f, 1f, 1f), "Rotation / Ability Timers");
		ImGuiNET.ImGui.Separator();
		foreach (var entry in rotationEntries)
		{
			shown.Add(entry.Ability);
			RotationAbility item = entry.Ability;
			long remainingCooldownMs = entry.RemainingMs;
			long totalMs = Math.Max(item.CooldownMs, remainingCooldownMs);
			float progress = (totalMs > 0) ? (float)((double)remainingCooldownMs / (double)totalMs) : 0f;
			string countdown = $"{remainingCooldownMs / 1000.0:F1}s";
			System.Numerics.Vector4 rowBg = new System.Numerics.Vector4(0.05f, 0.10f, 0.20f, 0.6f);
			System.Numerics.Vector4 barColor = new System.Numerics.Vector4(0.20f, 0.50f, 0.95f, 1f);
			System.Numerics.Vector4 countdownColor = new System.Numerics.Vector4(0.55f, 0.75f, 1f, 1f);
			ImGuiNET.ImGui.PushStyleColor(ImGuiNET.ImGuiCol.FrameBg, rowBg);
			ImGuiNET.ImGui.PushStyleColor(ImGuiNET.ImGuiCol.PlotHistogram, barColor);
			ImGuiNET.ImGui.PushStyleColor(ImGuiNET.ImGuiCol.Text, new System.Numerics.Vector4(1f, 1f, 1f, 1f));
			float avail = ImGuiNET.ImGui.GetContentRegionAvail().X;
			float cdWidth = 42f;
			float barWidth = avail - cdWidth - 4f;
			if (barWidth < 40f) barWidth = 40f;
			string barLabel = item.Name ?? "";
			if (item.UsesPerRest > 0)
			{
				int left = Math.Max(0, item.UsesPerRest - item.UsesThisRest);
				barLabel += $"  ({left}/{item.UsesPerRest} left)";
			}
			ImGuiNET.ImGui.ProgressBar(progress, new System.Numerics.Vector2(barWidth, 14f), barLabel);
			ImGuiNET.ImGui.PopStyleColor(3);
			ImGuiNET.ImGui.SameLine(0, 4);
			ImGuiNET.ImGui.TextColored(countdownColor, countdown);
		}
		foreach (RotationAbility item in limited)
		{
			if (shown.Contains(item) || item.UsesPerRest <= 0)
			{
				continue;
			}
			int left = Math.Max(0, item.UsesPerRest - item.UsesThisRest);
			System.Numerics.Vector4 leftColor = (left > 0) ? new System.Numerics.Vector4(0.55f, 0.75f, 1f, 1f) : new System.Numerics.Vector4(0.9f, 0.45f, 0.45f, 1f);
			ImGuiNET.ImGui.TextColored(leftColor, $"{item.Name ?? ""}  {left}/{item.UsesPerRest} uses left");
		}
	}

private static string FormatTime(int seconds)
	{
		if (seconds < 0)
		{
			seconds = 0;
		}
		if (seconds < 60)
		{
			return $"{seconds}s";
		}
		int minutes = seconds / 60;
		int remainingSeconds = seconds % 60;
		return $"{minutes}m {remainingSeconds:D2}s";
	}

	private static string BuffLabel(string name, BuffRemaining buff)
	{
		string label = name ?? "";
		if (buff != null && buff.StackSize > 1)
		{
			label += $" x{buff.StackSize}";
		}
		if (buff != null && buff.AblativeReduction > 0)
		{
			label += $" [pts {buff.AblativeReduction}]";
		}
		if (buff != null && buff.AblativeResistance > 0)
		{
			label += $" [res {buff.AblativeResistance}]";
		}
		return label;
	}

	private void RenderBuffs()
	{
		BuffManager buffManager = _plugin.BuffManager;
		if (buffManager == null)
		{
			// (per-frame HUD log removed)
			return;
		}
		var activeBuffs = new System.Collections.Generic.List<System.Tuple<RotationAbility, BuffRemaining>>();
		int bfTotal = 0;
		foreach (RotationAbility item in _plugin.BuffOrder)
		{
			if (item.ReferenceDid.GetValueOrDefault() == 0)
			{
				continue;
			}
			bfTotal++;
			uint cachedEffect = _plugin.GameCache.GetCachedEffectDid(item.ReferenceDid.Value);
			BuffRemaining buffRemaining = buffManager.GetEffectRemaining(item.ReferenceDid.Value, cachedEffect, item.Name, item.EffectDids);
			if (!buffRemaining.IsActive)
			{
				continue;
			}
			activeBuffs.Add(System.Tuple.Create(item, buffRemaining));
		}
		if (activeBuffs.Count == 0)
		{
			// (per-frame HUD log removed)
			return;
		}
		ImGuiNET.ImGui.TextColored(new System.Numerics.Vector4(0.55f, 0.95f, 0.65f, 1f), "Active Buffs");
		ImGuiNET.ImGui.Separator();
		foreach (var pair in activeBuffs)
		{
			RotationAbility item = pair.Item1;
			BuffRemaining buffRemaining = pair.Item2;
			string buffLabel = BuffLabel(item.Name, buffRemaining);
			System.Numerics.Vector4 rowBg = new System.Numerics.Vector4(0.08f, 0.16f, 0.10f, 0.6f);
			System.Numerics.Vector4 barColor = new System.Numerics.Vector4(0.20f, 0.75f, 0.35f, 1f);
			System.Numerics.Vector4 countdownColor = new System.Numerics.Vector4(0.55f, 0.95f, 0.65f, 1f);
			if (buffRemaining.RemainingSeconds == int.MaxValue)
			{
				ImGuiNET.ImGui.TextColored(countdownColor, buffLabel);
				continue;
			}
			long buffDurMs = (long)item.DurationMinutes * 60000L + (long)item.DurationSeconds * 1000L;
			if (buffDurMs <= 0)
			{
				buffDurMs = item.BuffDurationMs;
			}
			int num = (int)(buffDurMs / 1000);
			if (num <= 0)
			{
				ImGuiNET.ImGui.TextColored(countdownColor, $"{buffLabel}  {FormatTime(buffRemaining.RemainingSeconds)}");
				continue;
			}
			float progress = (float)((double)buffRemaining.RemainingSeconds / (double)num);
			ImGuiNET.ImGui.PushStyleColor(ImGuiNET.ImGuiCol.FrameBg, rowBg);
			ImGuiNET.ImGui.PushStyleColor(ImGuiNET.ImGuiCol.PlotHistogram, barColor);
			ImGuiNET.ImGui.PushStyleColor(ImGuiNET.ImGuiCol.Text, new System.Numerics.Vector4(1f, 1f, 1f, 1f));
			float avail = ImGuiNET.ImGui.GetContentRegionAvail().X;
			float cdWidth = 52f;
			float barWidth = avail - cdWidth - 4f;
			if (barWidth < 40f) barWidth = 40f;
			ImGuiNET.ImGui.ProgressBar(progress, new System.Numerics.Vector2(barWidth, 14f), buffLabel);
			ImGuiNET.ImGui.PopStyleColor(3);
			ImGuiNET.ImGui.SameLine(0, 4);
			ImGuiNET.ImGui.TextColored(countdownColor, FormatTime(buffRemaining.RemainingSeconds));
		}
		// (per-frame HUD log removed)
	}

}

public class ImGuiConfigWindow
{
	private readonly RotationHelperPlugin _plugin;

	private string _search = "";

	private readonly List<HotbarAbility> _hotbarAbilities = new List<HotbarAbility>();

	private bool _manualCdMode;


	private string _statusMessage = "";

	private int _editToggleIndex = -1;

	private string _editToggleDid = "";

	private string _editToggleExpected = "";

	private string _loadProfileSelection = "";

	private List<string> _loadProfiles = new List<string>();

	private bool _scannedOnOpen;

	private bool _closeRequested;

	private static readonly string[] KeyOptions = new string[56]
	{
		"None", "L.Mouse", "R.Mouse", "Cancel", "M.Mouse", "X1.Mouse", "X2.Mouse", "Backspace", "Tab", "Enter",
		"Shift", "Ctrl", "Alt", "Pause", "CapsLock", "Esc", "Space", "PageUp", "PageDown", "End",
		"Home", "Left", "Up", "Right", "Down", "PrtScn", "Insert", "Delete", "D0", "D1",
		"D2", "D3", "D4", "D5", "D6", "D7", "D8", "D9", "A", "B",
		"C", "D", "E", "F", "G", "H", "I", "J", "K", "L",
		"M", "N", "O", "P", "Q", "R"
	};

	public ImGuiConfigWindow(RotationHelperPlugin plugin)
	{
		_plugin = plugin;
	}

	public void Render()
	{
		RotationConfig config = _plugin._config;
		if (config == null)
		{
			return;
		}
		ImGuiNET.ImGui.SetNextWindowSize(new System.Numerics.Vector2(920f, 640f), ImGuiNET.ImGuiCond.FirstUseEver);
		bool open = _plugin._showConfigWindow;
		ImGuiNET.ImGui.SetNextWindowBgAlpha(0.95f);
		if (ImGuiNET.ImGui.Begin($"Rotation Helper - Setup##{RotationHelperPlugin.PluginGuid}", ref open, ImGuiNET.ImGuiWindowFlags.NoCollapse))
		{
			if (!_scannedOnOpen)
			{
				_scannedOnOpen = true;
				ScanHotbarFromGame();
			}
			RenderStatus();
			if (ImGuiNET.ImGui.BeginTabBar("##tabs"))
			{
				bool tabRotation = ImGuiNET.ImGui.BeginTabItem("Rotation");
				UiHelp.Tooltip("Your damage rotation lists (Casual and Nuke), target rules and auto-target options.");
				if (tabRotation)
				{
					RenderRotationTab();
					ImGuiNET.ImGui.EndTabItem();
				}
				bool tabToggles = ImGuiNET.ImGui.BeginTabItem("Toggle Buffs");
				UiHelp.Tooltip("Toggle abilities (like Power Attack) that stay switched on.");
				if (tabToggles)
				{
					RenderToggleTab();
					ImGuiNET.ImGui.EndTabItem();
				}
				bool tabBuffs = ImGuiNET.ImGui.BeginTabItem("Buffs");
				UiHelp.Tooltip("Buffs the plugin casts again for you, with a scope and a timer or automatic mode for each buff.");
				if (tabBuffs)
				{
					RenderBuffsTab();
					ImGuiNET.ImGui.EndTabItem();
				}
				bool tabEmergency = ImGuiNET.ImGui.BeginTabItem("Emergency");
				UiHelp.Tooltip("Heals and other abilities that fire when your health or a party member's health drops below the limit you set.");
				if (tabEmergency)
				{
					RenderEmergencyTab();
					ImGuiNET.ImGui.EndTabItem();
				}
				bool tabHud = ImGuiNET.ImGui.BeginTabItem("HUD");
				UiHelp.Tooltip("Settings for the small HUD window in the game.");
				if (tabHud)
				{
					RenderHudTab();
					ImGuiNET.ImGui.EndTabItem();
				}
				bool tabSettings = ImGuiNET.ImGui.BeginTabItem("Settings");
				UiHelp.Tooltip("Trigger keys, press delays and profiles.");
				if (tabSettings)
				{
					RenderSettingsTab();
					ImGuiNET.ImGui.EndTabItem();
				}
				ImGuiNET.ImGui.EndTabBar();
			}
		}
		ImGuiNET.ImGui.End();
		if (_closeRequested)
		{
			_closeRequested = false;
			open = false;
		}
		_plugin._showConfigWindow = open;
		_plugin.WindowVisible = open;
		if (!open)
		{
			_scannedOnOpen = false;
		}
		RenderToggleEditPopup();
	}

	private void RenderStatus()
	{
		string text = ((_plugin.IsRunning && _plugin.BuffIsRunning) ? "Status: ROTATION + BUFFS RUNNING" : (_plugin.IsRunning ? "Status: ROTATION RUNNING" : (_plugin.BuffIsRunning ? "Status: BUFFS RUNNING" : "Status: Idle")));
		System.Numerics.Vector4 color = (_plugin.IsRunning || _plugin.BuffIsRunning) ? new System.Numerics.Vector4(1f, 0.78f, 0.2f, 1f) : new System.Numerics.Vector4(0.6f, 1f, 0.6f, 1f);
		ImGuiNET.ImGui.TextColored(color, text);
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Save & Close"))
		{
			SaveAll();
			_closeRequested = true;
		}
		UiHelp.Tooltip("Save all settings and close this window.");
		if (!string.IsNullOrEmpty(_statusMessage))
		{
			ImGuiNET.ImGui.SameLine();
			ImGuiNET.ImGui.TextColored(new System.Numerics.Vector4(0.6f, 0.8f, 1f, 1f), _statusMessage);
		}
		ImGuiNET.ImGui.Separator();
	}

	private void RenderLeftPanel(float height)
	{
		if (!ImGuiNET.ImGui.BeginChild("##left", new System.Numerics.Vector2(280f, height), ImGuiNET.ImGuiChildFlags.Borders))
		{
			ImGuiNET.ImGui.EndChild();
			return;
		}
		ImGuiNET.ImGui.Text("Search:");
		ImGuiNET.ImGui.SetNextItemWidth(-1f);
		ImGuiNET.ImGui.InputText("##search", ref _search, 128);
		UiHelp.Tooltip("Type here to filter the ability list by name.");
		ImGuiNET.ImGui.Text("Abilities (Ctrl+click multi):");
		if (ImGuiNET.ImGui.BeginChild("##list", new System.Numerics.Vector2(-1f, height - 130f), ImGuiNET.ImGuiChildFlags.Borders))
		{
			string text = (_search ?? "").Trim();
			foreach (HotbarAbility item in _hotbarAbilities)
			{
				if (string.IsNullOrEmpty(text) || (item.Name ?? "").IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
				{
					bool selected = _abilitySelection.Contains(item);
					float listItemWidth = ImGuiNET.ImGui.GetContentRegionAvail().X;
					if (ImGuiNET.ImGui.Selectable(item.Display, selected, ImGuiNET.ImGuiSelectableFlags.AllowDoubleClick))
					{
						if (ImGuiNET.ImGui.GetIO().KeyCtrl)
						{
							if (selected)
							{
								_abilitySelection.Remove(item);
							}
							else
							{
								_abilitySelection.Add(item);
							}
						}
						else
						{
							_abilitySelection.Clear();
							_abilitySelection.Add(item);
						}
					}
					ShowTruncatedTooltip(item.Display, listItemWidth);
					UiHelp.Tooltip("Click to select this ability. Ctrl+click to select more than one.");
				}
			}
		}
		ImGuiNET.ImGui.EndChild();
		string addLabel = _editNukeTab ? "Add -> Nuke" : "Add -> Casual";
		if (ImGuiNET.ImGui.Button(addLabel))
		{
			AddSelectedAbilities();
		}
		UiHelp.Tooltip(_editNukeTab ? "Add the selected abilities to the Nuke rotation list." : "Add the selected abilities to the Casual rotation list.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Add -> Toggle"))
		{
			AddToggleSelection();
		}
		UiHelp.Tooltip("Add the selected abilities to Toggle Buffs. Toggle Buffs keep a toggle (like Power Attack) switched on.");
		if (ImGuiNET.ImGui.Button("Add -> Buffs"))
		{
			AddBuffSelection();
		}
		UiHelp.Tooltip("Add the selected abilities to Buffs. The plugin casts these again on a timer or when the buff is missing.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Add -> Emergency"))
		{
			AddEmergencySelection();
		}
		UiHelp.Tooltip("Add the selected abilities to Emergency. Emergency abilities fire when health drops below the limit you set.");
		if (ImGuiNET.ImGui.Button("Scan Hotbar"))
		{
			ScanHotbarFromGame();
		}
		UiHelp.Tooltip("Read your hotbar again. Use this after you add or move abilities on your hotbar.");
		ImGuiNET.ImGui.EndChild();
	}

	private readonly List<HotbarAbility> _abilitySelection = new List<HotbarAbility>();

	private sealed class RotationListUi
	{
		public int Selected = -1;
		public int DragFrom = -1;
		public int DragTo = -1;
	}

	private readonly RotationListUi _casualUi = new RotationListUi();

	private readonly RotationListUi _nukeUi = new RotationListUi();

	private bool _editNukeTab;

	private void RenderRotationTab()
	{
		float avail = ImGuiNET.ImGui.GetContentRegionAvail().X;
		RenderLeftPanel(ImGuiNET.ImGui.GetContentRegionAvail().Y);
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.BeginChild("##rotright", new System.Numerics.Vector2(avail - 290f, 0f)))
		{
			RotationConfig config = _plugin._config;
			ImGuiNET.ImGui.Text("Controls");
			if (ImGuiNET.ImGui.Button("Auto All"))
			{
				SetAllRotationAutocast(true);
			}
			UiHelp.Tooltip("Turn on Autocast for every ability in the open rotation list (Casual or Nuke).");
			ImGuiNET.ImGui.SameLine();
			if (ImGuiNET.ImGui.Button("Disable All"))
			{
				SetAllRotationAutocast(false);
			}
			UiHelp.Tooltip("Turn off Autocast for every ability in the open rotation list.");
			ImGuiNET.ImGui.SameLine();
			if (ImGuiNET.ImGui.Button("Auto CD"))
			{
				_manualCdMode = false;
			}
			UiHelp.Tooltip("Cooldown mode: use the cooldown the plugin finds for each ability.");
			ImGuiNET.ImGui.SameLine();
			if (ImGuiNET.ImGui.Button("Manual CD"))
			{
				_manualCdMode = true;
			}
			UiHelp.Tooltip("Cooldown mode: type the cooldown for each ability yourself in the CD(s) column.");
			bool onTarget = config.AutocastRotationOnTarget;
			if (ImGuiNET.ImGui.Checkbox("Enemy target only", ref onTarget))
			{
				config.AutocastRotationOnTarget = onTarget;
				_plugin.SaveConfig();
			}
			UiHelp.Tooltip("When on, the rotation fires only when an enemy is selected. When off, it also fires with no target.");
			bool melee = config.MeleeRangeEnabled;
			if (ImGuiNET.ImGui.Checkbox("Melee range check", ref melee))
			{
				config.MeleeRangeEnabled = melee;
				_plugin.SaveConfig();
			}
			UiHelp.Tooltip("When on, the rotation fires only when your target is within melee reach.");
			bool furthest = config.AutoTargetFurthestEnemy;
			if (ImGuiNET.ImGui.Checkbox("Auto target furthest", ref furthest))
			{
				config.AutoTargetFurthestEnemy = furthest;
				_plugin.SaveConfig();
			}
			UiHelp.Tooltip("When on, the plugin selects the furthest enemy in range for you.");
			bool closest = config.AutoTargetClosestEnemy;
			if (ImGuiNET.ImGui.Checkbox("Auto target closest enemy", ref closest))
			{
				config.AutoTargetClosestEnemy = closest;
				_plugin.SaveConfig();
			}
			UiHelp.Tooltip("When on, the plugin selects the closest enemy in range for you.");
			bool preferChamp = config.PreferChampionTargets;
			if (ImGuiNET.ImGui.Checkbox("Prefer Reaper > champion > caster > normal", ref preferChamp))
			{
				config.PreferChampionTargets = preferChamp;
				_plugin.SaveConfig();
			}
			UiHelp.Tooltip("When on, auto target picks the most dangerous enemy first: Reaper, then champion, then caster, then normal.");
			bool ips = config.ImprovedPreciseShot;
			if (ImGuiNET.ImGui.Checkbox("Improved Precise Shot", ref ips))
			{
				config.ImprovedPreciseShot = ips;
				_plugin.SaveConfig();
			}
			UiHelp.Tooltip("When on, auto target tries to pick an enemy that lines up with more enemies, so Improved Precise Shot hits more of them.");
			float range = config.AutoTargetMaxRange;
			ImGuiNET.ImGui.SetNextItemWidth(120f);
			if (ImGuiNET.ImGui.InputFloat("Max Range", ref range))
			{
				config.AutoTargetMaxRange = Math.Max(0f, range);
				_plugin.SaveConfig();
			}
			UiHelp.Tooltip("Furthest distance (in game units) that auto target looks for enemies.");
			float cluster = config.ClusterRadius;
			ImGuiNET.ImGui.SetNextItemWidth(120f);
			if (ImGuiNET.ImGui.InputFloat("Cluster Radius", ref cluster))
			{
				config.ClusterRadius = cluster;
				_plugin.SaveConfig();
			}
			UiHelp.Tooltip("Radius (in game units) used to group nearby enemies for the Near count.");
			double? targetDistance = _plugin.GetTargetDistance();
			ImGuiNET.ImGui.Text($"Target dist: {(targetDistance.HasValue ? $"{targetDistance.Value:F1}" : "--")}");
			bool nearDebug = config.ShowNearRadiusDebug;
			if (ImGuiNET.ImGui.Checkbox("Show Near radius debug", ref nearDebug))
			{
				config.ShowNearRadiusDebug = nearDebug;
				_plugin.SaveConfig();
			}
			UiHelp.Tooltip("Write a log line that explains the Near count for each ability. Use it to fix Near problems.");
			float nearRadius = config.NearRadiusUnits;
			ImGuiNET.ImGui.SetNextItemWidth(120f);
			if (ImGuiNET.ImGui.InputFloat("Near radius (units)", ref nearRadius))
			{
				config.NearRadiusUnits = nearRadius;
				_plugin.SaveConfig();
			}
			UiHelp.Tooltip("Radius (in game units) used to count enemies for the Near column.");
			ImGuiNET.ImGui.Separator();
			ImGuiNET.ImGui.Text("Ability Lists");
			ImGuiNET.ImGui.TextColored(new System.Numerics.Vector4(0.65f, 0.65f, 0.65f, 1f), "Casual is the current Rotation list. Nuke is a second list for burst fights. Switch the live mode with the Nuke Mode / Casual Mode buttons in the HUD.");
			if (ImGuiNET.ImGui.BeginTabBar("##editmodes"))
			{
				bool casualTab = ImGuiNET.ImGui.BeginTabItem("Casual");
				UiHelp.Tooltip("Edit the Casual rotation list. This is the normal rotation.");
				if (casualTab)
				{
					_editNukeTab = false;
					RenderModeList(_plugin.Rotation, _plugin.SaveRotation, "##rottableCasual", "Rotation Abilities (Casual)", _casualUi);
					ImGuiNET.ImGui.EndTabItem();
				}
				bool nukeTab = ImGuiNET.ImGui.BeginTabItem("Nuke");
				UiHelp.Tooltip("Edit the Nuke rotation list. Use it for burst fights.");
				if (nukeTab)
				{
					_editNukeTab = true;
					RenderModeList(_plugin.NukeRotation, _plugin.SaveNukeRotation, "##rottableNuke", "Rotation Abilities (Nuke)", _nukeUi);
					ImGuiNET.ImGui.EndTabItem();
				}
				ImGuiNET.ImGui.EndTabBar();
			}
		}
		ImGuiNET.ImGui.EndChild();
	}

	private void RenderModeList(List<RotationAbility> list, Action save, string tableId, string title, RotationListUi ui)
	{
		ImGuiNET.ImGui.Text(title);
		ImGuiNET.ImGui.TextColored(new System.Numerics.Vector4(0.65f, 0.65f, 0.65f, 1f), "Drag a row by its name to change the order.");
		RenderRotationTable(list, save, tableId, ui);
		ImGuiNET.ImGui.Separator();
		if (ImGuiNET.ImGui.Button("Remove"))
		{
			RemoveSelectedRotation(list, save, ui);
		}
		UiHelp.Tooltip("Remove the selected ability from this list.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Up"))
		{
			MoveRotation(list, save, ui, -1);
		}
		UiHelp.Tooltip("Move the selected ability up one place in the list.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Down"))
		{
			MoveRotation(list, save, ui, 1);
		}
		UiHelp.Tooltip("Move the selected ability down one place in the list.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Remove All"))
		{
			list.Clear();
			ui.Selected = -1;
			save();
		}
		UiHelp.Tooltip("Remove every ability from this list.");
	}

	private static bool IsTextTruncated(string text, float availableWidth)
	{
		if (string.IsNullOrEmpty(text) || availableWidth <= 0f)
		{
			return false;
		}
		ImGuiNET.ImGuiStylePtr style = ImGuiNET.ImGui.GetStyle();
		float usable = availableWidth - (style.CellPadding.X * 2f) - 2f;
		if (usable <= 0f)
		{
			return true;
		}
		return ImGuiNET.ImGui.CalcTextSize(text).X > usable;
	}

	private static void ShowTruncatedTooltip(string text, float availableWidth)
	{
		if (!IsTextTruncated(text, availableWidth))
		{
			return;
		}
		if (ImGuiNET.ImGui.IsItemHovered())
		{
			ImGuiNET.ImGui.SetTooltip(text);
		}
	}

	private void RenderRotationTable(List<RotationAbility> list, Action save, string tableId, RotationListUi ui)
	{
		int removeAt = -1;
		bool manualCd = _manualCdMode;
		if (ImGuiNET.ImGui.BeginTable(tableId, 8,
			ImGuiNET.ImGuiTableFlags.Borders |
			ImGuiNET.ImGuiTableFlags.RowBg |
			ImGuiNET.ImGuiTableFlags.ScrollY |
			ImGuiNET.ImGuiTableFlags.Resizable |
			ImGuiNET.ImGuiTableFlags.SizingStretchProp,
			new System.Numerics.Vector2(0f, 260f)))
		{
			ImGuiNET.ImGui.TableSetupColumn("Auto", ImGuiNET.ImGuiTableColumnFlags.WidthFixed, 48f);
			ImGuiNET.ImGui.TableSetupColumn("Ability", ImGuiNET.ImGuiTableColumnFlags.WidthStretch, 1f);
			ImGuiNET.ImGui.TableSetupColumn("CD(s)", ImGuiNET.ImGuiTableColumnFlags.WidthFixed, 74f);
			ImGuiNET.ImGui.TableSetupColumn("Near", ImGuiNET.ImGuiTableColumnFlags.WidthFixed, 64f);
			ImGuiNET.ImGui.TableSetupColumn("HP%", ImGuiNET.ImGuiTableColumnFlags.WidthFixed, 64f);
			ImGuiNET.ImGui.TableSetupColumn("SP%", ImGuiNET.ImGuiTableColumnFlags.WidthFixed, 64f);
			ImGuiNET.ImGui.TableSetupColumn("Champion", ImGuiNET.ImGuiTableColumnFlags.WidthFixed, 134f);
			ImGuiNET.ImGui.TableSetupColumn("", ImGuiNET.ImGuiTableColumnFlags.WidthFixed, 30f);
			ImGuiNET.ImGui.TableHeadersRow();
			for (int i = 0; i < list.Count; i++)
			{
				RotationAbility ability = list[i];
				ImGuiNET.ImGui.TableNextRow();
				ImGuiNET.ImGui.TableNextColumn();
				ImGuiNET.ImGui.PushID(i);
				bool autocast = ability.Autocast;
				if (ImGuiNET.ImGui.Checkbox("##auto", ref autocast))
				{
					ability.Autocast = autocast;
					save();
				}
				UiHelp.Tooltip("Autocast: when on, the rotation uses this ability without a key press.");
				ImGuiNET.ImGui.TableNextColumn();
				bool selected = (i == ui.Selected);
				string abilityName = string.IsNullOrEmpty(ability.Name) ? "(unnamed)" : ability.Name;
				System.Numerics.Vector2 cellMin = ImGuiNET.ImGui.GetCursorScreenPos();
				float cellWidth = ImGuiNET.ImGui.GetColumnWidth();
				if (ImGuiNET.ImGui.Selectable($"{abilityName}##sel", selected, ImGuiNET.ImGuiSelectableFlags.SpanAllColumns | ImGuiNET.ImGuiSelectableFlags.AllowOverlap))
				{
					ui.Selected = i;
				}
				System.Numerics.Vector2 selMin = ImGuiNET.ImGui.GetItemRectMin();
				System.Numerics.Vector2 selMax = ImGuiNET.ImGui.GetItemRectMax();
				if (ui.DragFrom < 0 && ImGuiNET.ImGui.IsItemActive() && ImGuiNET.ImGui.IsMouseDragging(ImGuiNET.ImGuiMouseButton.Left, 4f))
				{
					ui.DragFrom = i;
					ui.DragTo = i;
				}
				float rowPadY = ImGuiNET.ImGui.GetStyle().CellPadding.Y;
				float rowTop = selMin.Y - rowPadY;
				float rowBottom = selMax.Y + rowPadY;
				if (ui.DragFrom >= 0)
				{
					System.Numerics.Vector2 dragMouse = ImGuiNET.ImGui.GetMousePos();
					if (dragMouse.X >= selMin.X && dragMouse.X <= selMax.X && dragMouse.Y >= rowTop && dragMouse.Y <= rowBottom)
					{
						ui.DragTo = i;
					}
					if (ui.DragTo == i && ui.DragTo != ui.DragFrom)
					{
						float lineY = (ui.DragTo > ui.DragFrom) ? rowBottom : rowTop;
						ImGuiNET.ImGui.GetWindowDrawList().AddLine(
							new System.Numerics.Vector2(selMin.X, lineY),
							new System.Numerics.Vector2(selMax.X, lineY),
							ImGuiNET.ImGui.ColorConvertFloat4ToU32(new System.Numerics.Vector4(0.35f, 0.75f, 1f, 1f)),
							2f);
					}
				}
				if (ImGuiNET.ImGui.IsItemHovered())
				{
					System.Numerics.Vector2 mouse = ImGuiNET.ImGui.GetMousePos();
					bool overAbilityColumn = (mouse.X >= cellMin.X) && (mouse.X <= (cellMin.X + cellWidth));
					if (overAbilityColumn && IsTextTruncated(abilityName, cellWidth))
					{
						string extra = "";
						if (ability.School > 0 || ability.SPCost > 0)
						{
							extra = $"  (school={ability.School}, sp={ability.SPCost})";
						}
						ImGuiNET.ImGui.SetTooltip($"[{ability.KeyLabel}] {abilityName}{extra}");
					}
				}
				ImGuiNET.ImGui.TableNextColumn();
				if (manualCd)
				{
					double cdSec = (ability.CooldownMs > 0) ? ((double)ability.CooldownMs / 1000.0) : 0.0;
					ImGuiNET.ImGui.SetNextItemWidth(-1f);
					if (ImGuiNET.ImGui.InputDouble("##cd", ref cdSec))
					{
						ability.CooldownMs = (long)Math.Max(0.0, cdSec * 1000.0);
						save();
					}
					UiHelp.Tooltip("Cooldown in seconds. Manual CD mode uses this value.");
				}
				else
				{
					ImGuiNET.ImGui.TextColored(new System.Numerics.Vector4(0.6f, 0.6f, 0.6f, 1f), "Auto");
				}
				ImGuiNET.ImGui.TableNextColumn();
				int near = ability.MinNearbyEnemies;
				ImGuiNET.ImGui.SetNextItemWidth(-1f);
				if (ImGuiNET.ImGui.InputInt("##near", ref near))
				{
					ability.MinNearbyEnemies = Math.Max(0, near);
					save();
				}
				UiHelp.Tooltip("Only use this ability when at least this many enemies are close to the target. 0 = no limit.");
				ImGuiNET.ImGui.TableNextColumn();
				int hp = ability.TargetHpThreshold;
				ImGuiNET.ImGui.SetNextItemWidth(-1f);
				if (ImGuiNET.ImGui.InputInt("##hp", ref hp))
				{
					ability.TargetHpThreshold = Math.Clamp(hp, 0, 100);
					save();
				}
				UiHelp.Tooltip("Only use this ability when the target's health is at or below this percent. 0 = no limit.");
				ImGuiNET.ImGui.TableNextColumn();
				int sp = ability.MinSpThreshold;
				ImGuiNET.ImGui.SetNextItemWidth(-1f);
				if (ImGuiNET.ImGui.InputInt("##sp", ref sp))
				{
					ability.MinSpThreshold = Math.Clamp(sp, 0, 100);
					save();
				}
				UiHelp.Tooltip("Only use this ability when your spell points are at or above this percent. 0 = no limit.");
				ImGuiNET.ImGui.TableNextColumn();
				string champFilter = ability.ChampionFilter;
				if (string.IsNullOrEmpty(champFilter))
				{
					champFilter = "Any";
				}
				ImGuiNET.ImGui.SetNextItemWidth(-1f);
				bool champOpen = ImGuiNET.ImGui.BeginCombo("##champ", champFilter);
				UiHelp.Tooltip("Champion filter: Any = no filter, Champions only = use on champions, Skip champions = do not use on champions.");
				if (champOpen)
				{
					if (ImGuiNET.ImGui.Selectable("Any", champFilter == "Any"))
					{
						ability.ChampionFilter = "Any";
						save();
					}
					if (ImGuiNET.ImGui.Selectable("Champions only", champFilter == "Champions only"))
					{
						ability.ChampionFilter = "Champions only";
						save();
					}
					if (ImGuiNET.ImGui.Selectable("Skip champions", champFilter == "Skip champions"))
					{
						ability.ChampionFilter = "Skip champions";
						save();
					}
					ImGuiNET.ImGui.EndCombo();
				}
			ImGuiNET.ImGui.TableNextColumn();
			if (ImGuiNET.ImGui.SmallButton("X##rotDel"))
			{
				removeAt = i;
			}
			UiHelp.Tooltip("Remove this ability from the list.");
			ImGuiNET.ImGui.PopID();
		}
			ImGuiNET.ImGui.EndTable();
		}
		if (ui.DragFrom >= 0)
		{
			ImGuiNET.ImGui.SetMouseCursor(ImGuiNET.ImGuiMouseCursor.ResizeNS);
			if (ImGuiNET.ImGui.IsKeyPressed(ImGuiNET.ImGuiKey.Escape))
			{
				ui.DragFrom = -1;
				ui.DragTo = -1;
			}
			else if (ImGuiNET.ImGui.IsMouseReleased(ImGuiNET.ImGuiMouseButton.Left))
			{
				int dragFrom = ui.DragFrom;
				int dragTo = ui.DragTo;
				ui.DragFrom = -1;
				ui.DragTo = -1;
				if (dragTo >= 0 && dragTo != dragFrom && dragFrom < list.Count && dragTo < list.Count)
				{
					RotationAbility moved = list[dragFrom];
					list.RemoveAt(dragFrom);
					list.Insert(dragTo, moved);
					ui.Selected = dragTo;
					save();
				}
			}
		}
		if (removeAt >= 0 && removeAt < list.Count)
		{
			list.RemoveAt(removeAt);
			ui.Selected = -1;
			save();
		}
	}

	private void RenderToggleTab()
	{
		RotationConfig config = _plugin._config;
		ImGuiNET.ImGui.Text("Toggle Abilities");
		ImGuiNET.ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f), "Add toggles from the ability list via 'Add -> Toggle' on the Rotation tab.");
		if (ImGuiNET.ImGui.Button("Enable All"))
		{
			foreach (RotationAbility item in _plugin.ToggleBuffs)
			{
				item.Autocast = true;
			}
			_plugin.SaveToggleBuffs();
		}
		UiHelp.Tooltip("Turn on every toggle in this list.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Disable All"))
		{
			foreach (RotationAbility item2 in _plugin.ToggleBuffs)
			{
				item2.Autocast = false;
			}
			_plugin.SaveToggleBuffs();
		}
		UiHelp.Tooltip("Turn off every toggle in this list.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Detect All RefDids"))
		{
			_plugin.DiscoverTogglePropertyForAll();
			_plugin.SaveToggleBuffs();
		}
		UiHelp.Tooltip("Look up the game property that shows each toggle is on. Do this while the toggle is active in the game.");
		ImGuiNET.ImGui.Separator();
		if (ImGuiNET.ImGui.BeginChild("##toglist", new System.Numerics.Vector2(0f, 0f), ImGuiNET.ImGuiChildFlags.Borders))
		{
			for (int i = 0; i < _plugin.ToggleBuffs.Count; i++)
			{
				RotationAbility ability = _plugin.ToggleBuffs[i];
				ImGuiNET.ImGui.PushID(i);
				bool autocast = ability.Autocast;
				if (ImGuiNET.ImGui.Checkbox("##on", ref autocast))
				{
					ability.Autocast = autocast;
					_plugin.SaveToggleBuffs();
				}
				UiHelp.Tooltip("Active: when on, the plugin keeps this toggle switched on.");
				ImGuiNET.ImGui.SameLine();
				string label = (ability.ToggleStatePropertyDid != 0) ? $"{ability.Name} [0x{ability.ToggleStatePropertyDid:X8}]" : ability.Name;
				ImGuiNET.ImGui.Text(label);
				ImGuiNET.ImGui.SameLine();
				if (ImGuiNET.ImGui.SmallButton("X"))
				{
					_plugin.ToggleBuffs.RemoveAt(i);
					_plugin.SaveToggleBuffs();
					ImGuiNET.ImGui.PopID();
					break;
				}
				UiHelp.Tooltip("Remove this toggle from the list.");
				ImGuiNET.ImGui.SameLine();
				if (ImGuiNET.ImGui.SmallButton("Up"))
				{
					MoveToggleAt(i, -1);
				}
				UiHelp.Tooltip("Move this toggle up one place in the list.");
				ImGuiNET.ImGui.SameLine();
				if (ImGuiNET.ImGui.SmallButton("Down"))
				{
					MoveToggleAt(i, 1);
				}
				UiHelp.Tooltip("Move this toggle down one place in the list.");
				ImGuiNET.ImGui.SameLine();
				if (ImGuiNET.ImGui.SmallButton("Edit"))
				{
					_editToggleIndex = i;
					_editToggleDid = ((ability.ToggleStatePropertyDid == 0) ? "" : $"0x{ability.ToggleStatePropertyDid:X8}");
					_editToggleExpected = ability.ToggleExpectedValue ?? "1";
					ImGuiNET.ImGui.OpenPopup("##edittoggle");
				}
				UiHelp.Tooltip("Change the game property that shows whether this toggle is on.");
				ImGuiNET.ImGui.PopID();
			}
		}
		ImGuiNET.ImGui.EndChild();
	}

	private void RenderToggleEditPopup()
	{
		if (ImGuiNET.ImGui.BeginPopup("##edittoggle"))
		{
			ImGuiNET.ImGui.Text("Toggle state property");
			ImGuiNET.ImGui.SetNextItemWidth(220f);
			ImGuiNET.ImGui.InputText("Property DID (0x...)", ref _editToggleDid, 32);
			UiHelp.Tooltip("Game property ID that shows the toggle state. The Detect button fills this in for you.");
			ImGuiNET.ImGui.SetNextItemWidth(220f);
			ImGuiNET.ImGui.InputText("Expected when active", ref _editToggleExpected, 32);
			UiHelp.Tooltip("Value of that property when the toggle is on. Most toggles use 1.");
			if (ImGuiNET.ImGui.Button("OK"))
			{
				if (_editToggleIndex >= 0 && _editToggleIndex < _plugin.ToggleBuffs.Count)
				{
					RotationAbility ability = _plugin.ToggleBuffs[_editToggleIndex];
					string text = (_editToggleDid ?? "").Trim();
					if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
					{
						text = text.Substring(2);
					}
					ability.ToggleStatePropertyDid = (uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var result) ? result : 0u);
					ability.ToggleExpectedValue = _editToggleExpected;
					_plugin.SaveToggleBuffs();
				}
				ImGuiNET.ImGui.CloseCurrentPopup();
			}
			UiHelp.Tooltip("Save this toggle property.");
			ImGuiNET.ImGui.SameLine();
			if (ImGuiNET.ImGui.Button("Cancel"))
			{
				ImGuiNET.ImGui.CloseCurrentPopup();
			}
			UiHelp.Tooltip("Close this window without saving.");
			ImGuiNET.ImGui.EndPopup();
		}
	}

	private void RenderBuffsTab()
	{
		RotationConfig config = _plugin._config;
		if (ImGuiNET.ImGui.Button("+ Add Buff"))
		{
			_plugin.BuffOrder.Add(new RotationAbility
			{
				Name = $"New Buff {_plugin.BuffOrder.Count + 1}",
				BuffOnMissing = true,
				Autocast = true
			});
			_plugin.SaveBuffOrder();
		}
		UiHelp.Tooltip("Add a blank buff card to the list.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Manual All"))
		{
			SetAllBuffAutocast(true);
		}
		UiHelp.Tooltip("Set every buff to manual timer mode. The plugin casts each buff again when its timer runs out.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Missing All"))
		{
			foreach (RotationAbility item in _plugin.BuffOrder)
			{
				item.BuffOnMissing = true;
				item.Autocast = true;
			}
			_plugin.SaveBuffOrder();
		}
		UiHelp.Tooltip("Set every buff to automatic mode and turn Active on. The plugin casts each buff when the buff is missing.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Clear All"))
		{
			foreach (RotationAbility item2 in _plugin.BuffOrder)
			{
				item2.Autocast = false;
				item2.BuffOnMissing = false;
				item2.DurationMinutes = 0;
				item2.DurationSeconds = 0;
			}
			_plugin.SaveBuffOrder();
		}
		UiHelp.Tooltip("Turn off every buff and clear the manual timers. The buffs stay in the list.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Remove All"))
		{
			_plugin.BuffOrder.Clear();
			_plugin.SaveBuffOrder();
		}
		UiHelp.Tooltip("Remove every buff from the list.");
		bool wild = config.BuffDisableWilderness;
		if (ImGuiNET.ImGui.Checkbox("Disable in wilderness", ref wild))
		{
			config.BuffDisableWilderness = wild;
			_plugin.SaveConfig();
		}
		UiHelp.Tooltip("When on, the buff rotation does not run in wilderness areas.");
		ImGuiNET.ImGui.SameLine();
		bool pub = config.BuffDisablePublic;
		if (ImGuiNET.ImGui.Checkbox("Disable in public areas", ref pub))
		{
			config.BuffDisablePublic = pub;
			_plugin.SaveConfig();
		}
		UiHelp.Tooltip("When on, the buff rotation does not run in public areas such as towns.");
		ImGuiNET.ImGui.Separator();
		if (ImGuiNET.ImGui.BeginChild("##bufflist", new System.Numerics.Vector2(0f, 0f), ImGuiNET.ImGuiChildFlags.Borders))
		{
			if (_plugin.BuffOrder.Count == 0)
			{
				ImGuiNET.ImGui.TextColored(new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f), "No buffs configured. Click '+ Add Buff' above to add one.");
			}
			int removeAt = -1;
			for (int i = 0; i < _plugin.BuffOrder.Count; i++)
			{
				RotationAbility ability = _plugin.BuffOrder[i];
				ImGuiNET.ImGui.PushID(i);
				if (ImGuiNET.ImGui.CollapsingHeader($"#{i + 1}: {ability.Name}", ImGuiNET.ImGuiTreeNodeFlags.DefaultOpen))
				{
					if (ImGuiNET.ImGui.RadioButton("Automatic (cast when missing or expires)", ability.BuffOnMissing))
					{
						ability.BuffOnMissing = true;
						ability.Autocast = true;
						_plugin.SaveBuffOrder();
					}
					UiHelp.Tooltip("Automatic: cast this buff when the effect is missing or ends. This also turns Active on.");
					if (ImGuiNET.ImGui.RadioButton("Manual Timer", !ability.BuffOnMissing))
					{
						ability.BuffOnMissing = false;
						ability.Autocast = true;
						_plugin.SaveBuffOrder();
					}
					UiHelp.Tooltip("Manual Timer: cast this buff again when the timer you set runs out. This also turns Active on.");
					int mins = ability.DurationMinutes;
					ImGuiNET.ImGui.SetNextItemWidth(80f);
					if (ImGuiNET.ImGui.InputInt("Minutes", ref mins))
					{
						ability.DurationMinutes = Math.Clamp(mins, 0, 60);
						_plugin.SaveBuffOrder();
					}
					UiHelp.Tooltip("Manual timer length in minutes. Used with Manual Timer mode.");
					ImGuiNET.ImGui.SameLine();
					int secs = ability.DurationSeconds;
					ImGuiNET.ImGui.SetNextItemWidth(80f);
					if (ImGuiNET.ImGui.InputInt("Seconds", ref secs))
					{
						ability.DurationSeconds = Math.Clamp(secs, 0, 59);
						_plugin.SaveBuffOrder();
					}
					UiHelp.Tooltip("Manual timer length in seconds. Used with Manual Timer mode.");
					string buffScope = ability.BuffScope ?? "Self";
					string scopeLabel = ((buffScope == "Party") ? "Party only" : ((buffScope == "Both") ? "Self + Party" : "Self only"));
					ImGuiNET.ImGui.SetNextItemWidth(160f);
					bool scopeOpen = ImGuiNET.ImGui.BeginCombo("Scope", scopeLabel);
					UiHelp.Tooltip("Who gets this buff: Self only, Party only (other members), or Self + Party.");
					if (scopeOpen)
					{
						if (ImGuiNET.ImGui.Selectable("Self only", buffScope == "Self"))
						{
							ability.BuffScope = "Self";
							_plugin.SaveBuffOrder();
						}
						if (ImGuiNET.ImGui.Selectable("Party only (other members)", buffScope == "Party"))
						{
							ability.BuffScope = "Party";
							ability.RequiresTarget = true;
							_plugin.SaveBuffOrder();
						}
						if (ImGuiNET.ImGui.Selectable("Self + Party", buffScope == "Both"))
						{
							ability.BuffScope = "Both";
							ability.RequiresTarget = true;
							_plugin.SaveBuffOrder();
						}
						ImGuiNET.ImGui.EndCombo();
					}
					if (buffScope == "Self")
					{
						bool requires = ability.RequiresTarget;
						if (ImGuiNET.ImGui.Checkbox("Needs target before casting", ref requires))
						{
							ability.RequiresTarget = requires;
							_plugin.SaveBuffOrder();
						}
						UiHelp.Tooltip("When on, this self buff is cast only when you have a target selected.");
					}
					bool active = ability.Autocast;
					if (ImGuiNET.ImGui.Checkbox("Active", ref active))
					{
						ability.Autocast = active;
						_plugin.SaveBuffOrder();
					}
					UiHelp.Tooltip("Active: when on, the plugin casts this buff for you. When off, the plugin never casts this buff.");
					if (ImGuiNET.ImGui.SmallButton("Remove"))
					{
						removeAt = i;
					}
					UiHelp.Tooltip("Remove this buff from the list.");
					ImGuiNET.ImGui.SameLine();
					if (ImGuiNET.ImGui.SmallButton("Up"))
					{
						MoveBuffAt(i, -1);
					}
					UiHelp.Tooltip("Move this buff up one place in the cast order.");
					ImGuiNET.ImGui.SameLine();
					if (ImGuiNET.ImGui.SmallButton("Down"))
					{
						MoveBuffAt(i, 1);
					}
					UiHelp.Tooltip("Move this buff down one place in the cast order.");
				}
				ImGuiNET.ImGui.PopID();
			}
			if (removeAt >= 0)
			{
				_plugin.BuffOrder.RemoveAt(removeAt);
				_plugin.SaveBuffOrder();
			}
		}
		ImGuiNET.ImGui.EndChild();
	}

	private void RenderEmergencyTab()
	{
		RotationConfig config = _plugin._config;
		bool partyHeal = config.EmergencyPartyHeal;
		if (ImGuiNET.ImGui.Checkbox("Heal party members", ref partyHeal))
		{
			config.EmergencyPartyHeal = partyHeal;
			_plugin.SaveConfig();
		}
		UiHelp.Tooltip("When on, emergency heals can also heal party members.");
		float healRange = (float)config.HealRange;
		ImGuiNET.ImGui.SetNextItemWidth(120f);
		if (ImGuiNET.ImGui.InputFloat("Range (0=off)", ref healRange))
		{
			config.HealRange = healRange;
			_plugin.SaveConfig();
		}
		UiHelp.Tooltip("Max distance (in game units) to reach a party member. 0 turns the party range check off.");
		ImGuiNET.ImGui.Separator();
		if (ImGuiNET.ImGui.BeginTable("##emtable", 7,
			ImGuiNET.ImGuiTableFlags.Borders |
			ImGuiNET.ImGuiTableFlags.RowBg |
			ImGuiNET.ImGuiTableFlags.ScrollY |
			ImGuiNET.ImGuiTableFlags.ScrollX |
			ImGuiNET.ImGuiTableFlags.Resizable |
			ImGuiNET.ImGuiTableFlags.SizingStretchProp,
			new System.Numerics.Vector2(0f, 320f)))
		{
			ImGuiNET.ImGui.TableSetupColumn("Enabled", ImGuiNET.ImGuiTableColumnFlags.WidthFixed, 56f);
			ImGuiNET.ImGui.TableSetupColumn("Self HP%", ImGuiNET.ImGuiTableColumnFlags.WidthFixed, 74f);
			ImGuiNET.ImGui.TableSetupColumn("Party HP%", ImGuiNET.ImGuiTableColumnFlags.WidthFixed, 80f);
			ImGuiNET.ImGui.TableSetupColumn("Min #", ImGuiNET.ImGuiTableColumnFlags.WidthFixed, 60f);
			ImGuiNET.ImGui.TableSetupColumn("Scope", ImGuiNET.ImGuiTableColumnFlags.WidthFixed, 70f);
			ImGuiNET.ImGui.TableSetupColumn("Ability", ImGuiNET.ImGuiTableColumnFlags.WidthStretch, 180f);
			ImGuiNET.ImGui.TableSetupColumn("Actions", ImGuiNET.ImGuiTableColumnFlags.WidthFixed, 110f);
			ImGuiNET.ImGui.TableHeadersRow();
			int removeAt = -1;
			for (int i = 0; i < _plugin.Emergency.Count; i++)
			{
				RotationAbility ability = _plugin.Emergency[i];
				ImGuiNET.ImGui.TableNextRow();
				ImGuiNET.ImGui.TableNextColumn();
				ImGuiNET.ImGui.PushID(i);
				bool enabled = ability.Autocast;
				if (ImGuiNET.ImGui.Checkbox("##en", ref enabled))
				{
					ability.Autocast = enabled;
					_plugin.SaveEmergency();
				}
				UiHelp.Tooltip("Enabled: when on, this emergency ability can fire.");
				ImGuiNET.ImGui.TableNextColumn();
				int selfHp = (ability.SelfHpThreshold > 0) ? ability.SelfHpThreshold : ((ability.CooldownMs > 0) ? ((int)ability.CooldownMs) : 50);
				ImGuiNET.ImGui.SetNextItemWidth(-1f);
				if (ImGuiNET.ImGui.InputInt("##shp", ref selfHp))
				{
					int v = Math.Clamp(selfHp, 1, 100);
					ability.SelfHpThreshold = v;
					ability.CooldownMs = v;
					_plugin.SaveEmergency();
				}
				UiHelp.Tooltip("Fire when your health is at or below this percent.");
				ImGuiNET.ImGui.TableNextColumn();
				int partyHp = ability.PartyHpThreshold;
				ImGuiNET.ImGui.SetNextItemWidth(-1f);
				if (!config.EmergencyPartyHeal)
				{
					ImGuiNET.ImGui.BeginDisabled();
				}
				if (ImGuiNET.ImGui.InputInt("##php", ref partyHp) && config.EmergencyPartyHeal)
				{
					ability.PartyHpThreshold = Math.Clamp((partyHp == 0) ? 0 : partyHp, 1, 100);
					if (partyHp == 0)
					{
						ability.PartyHpThreshold = 0;
					}
					_plugin.SaveEmergency();
				}
				UiHelp.Tooltip("Fire when a party member's health is at or below this percent. 0 = off. Turn on 'Heal party members' first.");
				if (!config.EmergencyPartyHeal)
				{
					ImGuiNET.ImGui.EndDisabled();
				}
				ImGuiNET.ImGui.TableNextColumn();
				int count = ability.PartyCountThreshold;
				ImGuiNET.ImGui.SetNextItemWidth(-1f);
				if (ImGuiNET.ImGui.InputInt("##cnt", ref count))
				{
					ability.PartyCountThreshold = Math.Max(0, count);
					_plugin.SaveEmergency();
				}
				UiHelp.Tooltip("Fire only when at least this many party members are below the party health limit. 0 = no limit.");
				ImGuiNET.ImGui.TableNextColumn();
				string scope = ((ability.HealScope == "Self" || ability.HealScope == "Party") ? ability.HealScope : "Both");
				if (ImGuiNET.ImGui.SmallButton(scope + "##scope"))
				{
					ability.HealScope = ((scope == "Self") ? "Party" : ((scope == "Party") ? "Both" : "Self"));
					_plugin.SaveEmergency();
				}
				UiHelp.Tooltip("Heal scope: Self = only you, Party = only party members, Both = you and party members. Click to change it.");
				ImGuiNET.ImGui.TableNextColumn();
				string emergencyName = string.IsNullOrEmpty(ability.Name) ? "(unnamed)" : ability.Name;
				float emergencyColWidth = ImGuiNET.ImGui.GetColumnWidth();
				ImGuiNET.ImGui.TextUnformatted(emergencyName);
				ShowTruncatedTooltip(emergencyName, emergencyColWidth);
				ImGuiNET.ImGui.TableNextColumn();
				if (ImGuiNET.ImGui.SmallButton("X##rem"))
				{
					removeAt = i;
				}
				UiHelp.Tooltip("Remove this emergency ability from the list.");
				ImGuiNET.ImGui.SameLine();
				if (ImGuiNET.ImGui.SmallButton("Up##em"))
				{
					MoveEmergencyItem(i, -1);
				}
				UiHelp.Tooltip("Move this emergency ability up one place in the list.");
				ImGuiNET.ImGui.SameLine();
				if (ImGuiNET.ImGui.SmallButton("Down##em"))
				{
					MoveEmergencyItem(i, 1);
				}
				UiHelp.Tooltip("Move this emergency ability down one place in the list.");
				ImGuiNET.ImGui.PopID();
			}
			ImGuiNET.ImGui.EndTable();
			if (removeAt >= 0)
			{
				_plugin.Emergency.RemoveAt(removeAt);
				_plugin.SaveEmergency();
			}
		}
	}

	private void RenderHudTab()
	{
		RotationConfig config = _plugin._config;
		bool enabled = config.HudEnabled;
		if (ImGuiNET.ImGui.Checkbox("Enable HUD Overlay", ref enabled))
		{
			config.HudEnabled = enabled;
			_plugin.SaveConfig();
		}
		UiHelp.Tooltip("Show the small Rotation Helper window in the game.");
		ImGuiNET.ImGui.Text("Sections");
		RenderHudCheckbox("Show Target", config.HudShowTarget, delegate(bool v) { config.HudShowTarget = v; }, "Show the name and distance of your current target on the HUD.");
		RenderHudCheckbox("Show Cooldowns", config.HudShowCooldowns, delegate(bool v) { config.HudShowCooldowns = v; }, "Show the cooldown timers of rotation abilities on the HUD.");
		RenderHudCheckbox("Show Toggles", config.HudShowToggles, delegate(bool v) { config.HudShowToggles = v; }, "Show which toggle abilities are on.");
		RenderHudCheckbox("Show Buffs", config.HudShowBuffs, delegate(bool v) { config.HudShowBuffs = v; }, "Show your active buffs and their time left on the HUD.");
		RenderHudCheckbox("Show Paused Indicator", config.HudShowPaused, delegate(bool v) { config.HudShowPaused = v; }, "Show a PAUSED warning on the HUD when the plugin is paused.");
		RenderHudCheckbox("Show Mode Buttons (Nuke / Casual)", config.HudShowModeButtons, delegate(bool v) { config.HudShowModeButtons = v; }, "Show the Nuke Mode and Casual Mode buttons on the HUD.");
	}

	private void RenderHudCheckbox(string label, bool value, Action<bool> apply, string tip)
	{
		bool flag = value;
		if (ImGuiNET.ImGui.Checkbox(label, ref flag))
		{
			apply(flag);
			_plugin.SaveConfig();
		}
		UiHelp.Tooltip(tip);
	}

	private void RenderSettingsTab()
	{
		RotationConfig config = _plugin._config;
		ImGuiNET.ImGui.Text("Rotation Trigger");
		RenderKeyCombo("Trigger Key", config.TriggerKey, false, delegate(int v) { config.TriggerKey = v; }, "Key you hold down to run the rotation.");
		ImGuiNET.ImGui.SetNextItemWidth(120f);
		int delay = config.PressDelayMs;
		if (ImGuiNET.ImGui.InputInt("Between keys (ms)", ref delay))
		{
			config.PressDelayMs = Math.Clamp(delay, 50, 5000);
			_plugin.SaveConfig();
		}
		UiHelp.Tooltip("Wait time in milliseconds between two ability key presses.");
		RenderKeyCombo("Trigger Key 2", config.TriggerKey2, true, delegate(int v) { config.TriggerKey2 = v; }, "Optional second key you can hold down to run the rotation.");
		ImGuiNET.ImGui.Text("Buff Trigger");
		RenderKeyCombo("Buff Trigger Key", config.BuffTriggerKey, false, delegate(int v) { config.BuffTriggerKey = v; }, "Key you hold down to run the buff rotation.");
		ImGuiNET.ImGui.SetNextItemWidth(120f);
		int buffDelay = config.BuffPressDelayMs;
		if (ImGuiNET.ImGui.InputInt("Delay (ms)", ref buffDelay))
		{
			config.BuffPressDelayMs = Math.Clamp(buffDelay, 50, 5000);
			_plugin.SaveConfig();
		}
		UiHelp.Tooltip("Wait time in milliseconds between two buff key presses.");
		RenderKeyCombo("Pause Toggle Key", config.PauseToggleKey, true, delegate(int v) { config.PauseToggleKey = v; }, "Key that turns the plugin on and off (pause).");
		bool autoAttack = config.AutoAttackEnabled;
		if (ImGuiNET.ImGui.Checkbox("Auto Attack (toggle on if not active)", ref autoAttack))
		{
			config.AutoAttackEnabled = autoAttack;
			_plugin.SaveConfig();
		}
		UiHelp.Tooltip("When on, the plugin turns on the game's auto attack when it is off.");
		ImGuiNET.ImGui.Separator();
		ImGuiNET.ImGui.Text("Profile");
		if (ImGuiNET.ImGui.Button("Save Profile"))
		{
			_plugin.SaveProfileSnapshot();
			_statusMessage = "Profile saved for '" + _plugin.GetCharacterName() + "'";
		}
		UiHelp.Tooltip("Save this character's rotation and settings as they are now.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Revert to Saved"))
		{
			_statusMessage = _plugin.LoadProfileSnapshot() ? "Reverted to last saved profile" : "No saved snapshot to revert to";
		}
		UiHelp.Tooltip("Go back to the last saved profile for this character.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Reload Profile"))
		{
			ReloadProfile();
			_statusMessage = "Profile reloaded";
		}
		UiHelp.Tooltip("Load this character's profile from disk again.");
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Dump Properties"))
		{
			string text = Path.Combine(_plugin._pluginFolder, $"PropertyDump_{_plugin.GetCharacterName()}_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
			try
			{
				_plugin.DumpCharacterProperties(text);
				_statusMessage = "Dumped to " + text;
			}
			catch (Exception ex)
			{
				_statusMessage = "Dump failed: " + ex.Message;
			}
		}
		UiHelp.Tooltip("Write your character's game properties to a text file. Use it to help fix problems.");
		RefreshLoadProfiles();
		ImGuiNET.ImGui.SetNextItemWidth(240f);
		bool loadOpen = ImGuiNET.ImGui.BeginCombo("Load Profile", string.IsNullOrEmpty(_loadProfileSelection) ? "(select)" : _loadProfileSelection);
		UiHelp.Tooltip("Pick a saved profile (another character) to load.");
		if (loadOpen)
		{
			foreach (string profile in _loadProfiles)
			{
				if (ImGuiNET.ImGui.Selectable(profile, profile == _loadProfileSelection))
				{
					_loadProfileSelection = profile;
				}
			}
			ImGuiNET.ImGui.EndCombo();
		}
		ImGuiNET.ImGui.SameLine();
		if (ImGuiNET.ImGui.Button("Load"))
		{
			LoadSelectedProfile();
		}
		UiHelp.Tooltip("Load the profile you picked.");
	}

	private void RenderKeyCombo(string label, int vk, bool allowNone, Action<int> apply, string tip)
	{
		string current = KeyNameForVk(vk);
		ImGuiNET.ImGui.SetNextItemWidth(160f);
		bool open = ImGuiNET.ImGui.BeginCombo(label, current);
		UiHelp.Tooltip(tip);
		if (open)
		{
			if (allowNone && ImGuiNET.ImGui.Selectable("None", vk == 0))
			{
				apply(0);
				_plugin.SaveConfig();
			}
			foreach (string option in KeyOptions)
			{
				if (option == "None")
				{
					continue;
				}
				if (ImGuiNET.ImGui.Selectable(option, option == current))
				{
					apply(VkForKeyName(option));
					_plugin.SaveConfig();
				}
			}
			ImGuiNET.ImGui.EndCombo();
		}
	}

	private static string KeyNameForVk(int vk)
	{
		if (vk == 0)
		{
			return "None";
		}
		foreach (string option in KeyOptions)
		{
			if (VkForKeyName(option) == vk)
			{
				return option;
			}
		}
		return $"0x{vk:X2}";
	}

	private static int VkForKeyName(string name)
	{
		switch (name)
		{
		case "None":
			return 0;
		case "L.Mouse":
			return 1;
		case "R.Mouse":
			return 2;
		case "Cancel":
			return 3;
		case "M.Mouse":
			return 4;
		case "X1.Mouse":
			return 5;
		case "X2.Mouse":
			return 6;
		case "Backspace":
			return 8;
		case "Tab":
			return 9;
		case "Enter":
			return 13;
		case "Shift":
			return 16;
		case "Ctrl":
			return 17;
		case "Alt":
			return 18;
		case "Pause":
			return 19;
		case "CapsLock":
			return 20;
		case "Esc":
			return 27;
		case "Space":
			return 32;
		case "PageUp":
			return 33;
		case "PageDown":
			return 34;
		case "End":
			return 35;
		case "Home":
			return 36;
		case "Left":
			return 37;
		case "Up":
			return 38;
		case "Right":
			return 39;
		case "Down":
			return 40;
		case "PrtScn":
			return 44;
		case "Insert":
			return 45;
		case "Delete":
			return 46;
		default:
			if (name.Length == 2 && name[0] == 'D' && name[1] >= '0' && name[1] <= '9')
			{
				return 48 + (name[1] - 48);
			}
			if (name.Length == 1)
			{
				char c = name[0];
				if (c >= 'A' && c <= 'Z')
				{
					return 65 + (c - 65);
				}
			}
			return 0;
		}
	}

	private void SaveAll()
	{
		_plugin.SaveRotation();
		_plugin.SaveNukeRotation();
		_plugin.SaveBuffOrder();
		_plugin.SaveEmergency();
		_plugin.SaveToggleBuffs();
		_plugin.SaveConfig();
	}

	private void ReloadProfile()
	{
		RotationConfig config = _plugin._config;
		config.CharacterName = _plugin.GetCharacterName();
		_plugin.LoadConfig();
		_plugin.LoadRotation();
		_plugin.LoadNukeRotation();
		_plugin.LoadBuffOrder();
		_plugin.LoadEmergency();
		_plugin.LoadToggleBuffs();
	}

	private void RefreshLoadProfiles()
	{
		_loadProfiles.Clear();
		try
		{
			string accountDir = _plugin.GetAccountDir();
			if (Directory.Exists(accountDir))
			{
				foreach (string directory in Directory.GetDirectories(accountDir))
				{
					string name = Path.GetFileName(directory);
					if (Directory.GetFiles(directory, "*-rotation.json").Length != 0)
					{
						_loadProfiles.Add(name);
					}
				}
			}
			if (_loadProfiles.Count == 0)
			{
				string legacy = Path.Combine(_plugin._pluginFolder, "Character profiles");
				if (Directory.Exists(legacy))
				{
					foreach (string directory2 in Directory.GetDirectories(legacy))
					{
						_loadProfiles.Add(Path.GetFileName(directory2));
					}
				}
			}
			_loadProfiles.Sort();
			string currentName = _plugin._config?.CharacterName;
			if (_loadProfiles.Count > 0 && (string.IsNullOrEmpty(_loadProfileSelection) || !_loadProfiles.Contains(_loadProfileSelection)))
			{
				string match = _loadProfiles.Find((string p) => string.Equals(p, currentName, StringComparison.OrdinalIgnoreCase));
				_loadProfileSelection = match ?? _loadProfileSelection;
			}
		}
		catch
		{
		}
	}

		private void LoadSelectedProfile()
		{
			if (string.IsNullOrEmpty(_loadProfileSelection))
			{
				return;
			}
			try
			{
				JsonSerializerOptions options = new JsonSerializerOptions
				{
					WriteIndented = true
				};
				string path = Path.Combine(_plugin.GetAccountDir(), _loadProfileSelection);
				if (Directory.Exists(path))
				{
					string[] rotationFiles = Directory.GetFiles(path, "*-rotation.json");
					if (rotationFiles.Length != 0)
					{
						string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(rotationFiles[0]);
						string stem = fileNameWithoutExtension.Substring(0, fileNameWithoutExtension.Length - "-rotation".Length);
						string text = Path.Combine(path, stem + "-rotation.json");
						_plugin.Rotation = JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(text), options) ?? new List<RotationAbility>();
						string nukeText = Path.Combine(path, stem + "-nuke.json");
						_plugin.NukeRotation = (File.Exists(nukeText) ? JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(nukeText), options) : null) ?? new List<RotationAbility>();
						string text2 = Path.Combine(path, stem + "-bufforder.json");
						if (File.Exists(text2))
						{
							_plugin.BuffOrder = JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(text2), options) ?? new List<RotationAbility>();
						}
						string text3 = Path.Combine(path, stem + "-emergency.json");
						if (File.Exists(text3))
						{
							_plugin.Emergency = JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(text3), options) ?? new List<RotationAbility>();
						}
						string text4 = Path.Combine(path, stem + "-toggles.json");
						if (File.Exists(text4))
						{
							_plugin.ToggleBuffs = JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(text4), options) ?? new List<RotationAbility>();
						}
						string text5 = Path.Combine(path, stem + "-settings.json");
						if (File.Exists(text5))
						{
							RotationConfig rotationConfig = JsonSerializer.Deserialize<RotationConfig>(File.ReadAllText(text5), options);
							if (rotationConfig != null)
							{
								_plugin._config = rotationConfig;
							}
						}
						else if (_plugin._config != null)
						{
							_plugin.SaveConfig();
						}
						_plugin._config.CharacterName = _loadProfileSelection;
						_plugin._profileCharId = ParseStemCharId(stem);
						SaveAll();
						_statusMessage = "Loaded profile '" + _loadProfileSelection + "'";
						return;
					}
				}
			string legacyDir = Path.Combine(Path.Combine(_plugin._pluginFolder, "Character profiles"), _loadProfileSelection);
			_plugin.Rotation = JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(Path.Combine(legacyDir, "rotation.json")), options) ?? new List<RotationAbility>();
			string legacyNuke = Path.Combine(legacyDir, "nuke.json");
			_plugin.NukeRotation = (File.Exists(legacyNuke) ? JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(legacyNuke), options) : null) ?? new List<RotationAbility>();
			_plugin.BuffOrder = JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(Path.Combine(legacyDir, "bufforder.json")), options) ?? new List<RotationAbility>();
			_plugin.Emergency = JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(Path.Combine(legacyDir, "emergency.json")), options) ?? new List<RotationAbility>();
			_plugin.ToggleBuffs = JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(Path.Combine(legacyDir, "toggles.json")), options) ?? new List<RotationAbility>();
			RotationConfig rotationConfig2 = JsonSerializer.Deserialize<RotationConfig>(File.ReadAllText(Path.Combine(legacyDir, "config.json")), options);
			if (rotationConfig2 != null)
			{
				_plugin._config = rotationConfig2;
			}
			_plugin._config.CharacterName = _loadProfileSelection;
			_plugin._profileCharId = 0uL;
			if (_plugin._config == null)
				_plugin._config = new RotationConfig();
			_plugin._config.CharacterName = _loadProfileSelection;
			_plugin.SaveConfig();
			SaveAll();
			_statusMessage = "Loaded profile '" + _loadProfileSelection + "'";
		}
		catch (Exception ex)
		{
			_statusMessage = "Load failed: " + ex.Message;
		}
	}

	private static ulong ParseStemCharId(string stem)
	{
		int num = stem.LastIndexOf('-');
		if (num >= 0 && ulong.TryParse(stem.Substring(num + 1), out var result))
		{
			return result;
		}
		return 0uL;
	}

	private void SetAllRotationAutocast(bool value)
	{
		if (_editNukeTab)
		{
			foreach (RotationAbility item in _plugin.NukeRotation)
			{
				item.Autocast = value;
			}
			_plugin.SaveNukeRotation();
			return;
		}
		foreach (RotationAbility item in _plugin.Rotation)
		{
			item.Autocast = value;
		}
		_plugin.SaveRotation();
	}

	private void SetAllBuffAutocast(bool value)
	{
		foreach (RotationAbility item in _plugin.BuffOrder)
		{
			item.Autocast = value;
			if (value)
			{
				item.BuffOnMissing = false;
			}
		}
		_plugin.SaveBuffOrder();
	}

	private void RemoveSelectedRotation(List<RotationAbility> list, Action save, RotationListUi ui)
	{
		if (ui.Selected >= 0 && ui.Selected < list.Count)
		{
			list.RemoveAt(ui.Selected);
			if (ui.Selected >= list.Count)
			{
				ui.Selected = list.Count - 1;
			}
			save();
		}
	}

	private void MoveRotation(List<RotationAbility> list, Action save, RotationListUi ui, int direction)
	{
		int num = ui.Selected + direction;
		if (ui.Selected >= 0 && ui.Selected < list.Count && num >= 0 && num < list.Count)
		{
			RotationAbility value = list[ui.Selected];
			list[ui.Selected] = list[num];
			list[num] = value;
			ui.Selected = num;
			save();
		}
	}

	private void MoveToggleAt(int idx, int direction)
	{
		int num = idx + direction;
		if (idx >= 0 && idx < _plugin.ToggleBuffs.Count && num >= 0 && num < _plugin.ToggleBuffs.Count)
		{
			RotationAbility value = _plugin.ToggleBuffs[idx];
			_plugin.ToggleBuffs[idx] = _plugin.ToggleBuffs[num];
			_plugin.ToggleBuffs[num] = value;
			_plugin.SaveToggleBuffs();
		}
	}

	private void MoveBuffAt(int idx, int direction)
	{
		int num = idx + direction;
		if (idx >= 0 && idx < _plugin.BuffOrder.Count && num >= 0 && num < _plugin.BuffOrder.Count)
		{
			RotationAbility value = _plugin.BuffOrder[idx];
			_plugin.BuffOrder[idx] = _plugin.BuffOrder[num];
			_plugin.BuffOrder[num] = value;
			_plugin.SaveBuffOrder();
		}
	}

	private void MoveEmergencyItem(int idx, int direction)
	{
		int num = idx + direction;
		if (idx >= 0 && idx < _plugin.Emergency.Count && num >= 0 && num < _plugin.Emergency.Count)
		{
			RotationAbility value = _plugin.Emergency[idx];
			_plugin.Emergency[idx] = _plugin.Emergency[num];
			_plugin.Emergency[num] = value;
			_plugin.SaveEmergency();
		}
	}

	private void AddSelectedAbilities()
	{
		List<RotationAbility> target = _editNukeTab ? _plugin.NukeRotation : _plugin.Rotation;
		foreach (HotbarAbility hotbar in _abilitySelection)
		{
			if (hotbar == null)
			{
				continue;
			}
			RotationAbility ability = BuildAbilityFromHotbar(hotbar);
			_plugin.EnrichFromApi(ability);
			target.Add(ability);
		}
		if (_editNukeTab)
		{
			_plugin.SaveNukeRotation();
		}
		else
		{
			_plugin.SaveRotation();
		}
		_abilitySelection.Clear();
	}

	private void AddBuffSelection()
	{
		foreach (HotbarAbility hotbar in _abilitySelection)
		{
			if (hotbar == null)
			{
				continue;
			}
			RotationAbility ability = BuildAbilityFromHotbar(hotbar);
			_plugin.EnrichFromApi(ability);
			_plugin.DiscoverToggleProperty(ability);
			// A new buff starts Active in automatic mode, so it works at once.
			ability.Autocast = true;
			ability.BuffOnMissing = true;
			_plugin.BuffOrder.Add(ability);
		}
		_plugin.SaveBuffOrder();
		_abilitySelection.Clear();
	}

	private void AddEmergencySelection()
	{
		RotationConfig config = _plugin._config;
		foreach (HotbarAbility hotbar in _abilitySelection)
		{
			if (hotbar == null)
			{
				continue;
			}
			RotationAbility ability = BuildAbilityFromHotbar(hotbar);
			ability.CooldownMs = 50L;
			ability.SelfHpThreshold = 50;
			ability.Autocast = true;
			if (!string.IsNullOrEmpty(hotbar.ApiTargetType) || hotbar.ApiIsHarmful.HasValue)
			{
				ability.HealScope = ((hotbar.ApiIsHarmful == false) ? "Both" : "Self");
			}
			_plugin.Emergency.Add(ability);
		}
		_ = config;
		_plugin.SaveEmergency();
		_abilitySelection.Clear();
	}

	private void AddToggleSelection()
	{
		foreach (HotbarAbility hotbar in _abilitySelection)
		{
			if (hotbar == null)
			{
				continue;
			}
			RotationAbility ability = BuildAbilityFromHotbar(hotbar);
			ability.Autocast = true;
			_plugin.EnrichFromApi(ability);
			_plugin.DiscoverToggleProperty(ability);
			_plugin.ToggleBuffs.Add(ability);
		}
		_plugin.SaveToggleBuffs();
		_abilitySelection.Clear();
	}

	private static RotationAbility BuildAbilityFromHotbar(HotbarAbility hotbar)
	{
		int num = hotbar.BarId * 10 + hotbar.SlotId;
		if (num >= KeyOptions.Length)
		{
			num %= KeyOptions.Length;
		}
		string text = KeyOptions[num];
		RotationAbility rotationAbility = new RotationAbility();
		rotationAbility.Name = hotbar.Name;
		rotationAbility.VirtualKey = VkForKeyName(text);
		rotationAbility.KeyLabel = text;
		rotationAbility.CooldownMs = hotbar.CooldownMs;
		rotationAbility.BuffDurationMs = hotbar.BuffDurationMs;
		rotationAbility.CooldownTimerDid1 = hotbar.CooldownTimerDid1;
		rotationAbility.CooldownTimerDid2 = hotbar.CooldownTimerDid2;
		rotationAbility.CooldownTimerDid3 = hotbar.CooldownTimerDid3;
		rotationAbility.School = hotbar.School;
		rotationAbility.SPCost = hotbar.SPCost;
		rotationAbility.CommandValue = ((hotbar.CommandValue != 0) ? new uint?(hotbar.CommandValue) : null);
		rotationAbility.ReferenceDid = ((hotbar.ReferenceDid != 0) ? new uint?(hotbar.ReferenceDid) : null);
		rotationAbility.InvokeBar = ((uint)hotbar.BarId);
		rotationAbility.InvokeSlot = ((uint)hotbar.SlotId);
		return rotationAbility;
	}

	private void ScanHotbarFromGame()
	{
		try
		{
			_hotbarAbilities.Clear();
			_hotbarAbilities.AddRange(_plugin.ScanHotbar());
			foreach (RotationAbility item in _plugin.Rotation)
			{
				FillCooldownFromScan(item, _hotbarAbilities);
			}
			foreach (RotationAbility item in _plugin.NukeRotation)
			{
				FillCooldownFromScan(item, _hotbarAbilities);
			}
			foreach (HotbarAbility item2 in _hotbarAbilities)
			{
				if (item2.ReferenceDid != 0)
				{
					_plugin.EnrichHotbarFromApi(item2);
				}
			}
			_plugin.SaveRotation();
			_plugin.SaveNukeRotation();
			_plugin.SaveBuffOrder();
			_statusMessage = $"Found {_hotbarAbilities.Count} abilities";
		}
		catch (Exception ex)
		{
			_statusMessage = "Scan failed: " + ex.Message;
		}
		}


		private static void FillCooldownFromScan(RotationAbility ability, List<HotbarAbility> results)
	{
		if (ability.CooldownMs <= 0 && ability.ReferenceDid.HasValue && ability.ReferenceDid.Value != 0)
		{
			foreach (HotbarAbility result in results)
			{
				if (result.ReferenceDid == ability.ReferenceDid.Value && result.CooldownMs > 0)
				{
					ability.CooldownMs = result.CooldownMs;
					break;
				}
			}
		}
	}
}

internal static class NativeMethods
{
	[DllImport("user32.dll")]
	internal static extern short GetAsyncKeyState(int vKey);

	[DllImport("user32.dll")]
	internal static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

	internal const uint KEYEVENTF_KEYUP = 2u;

	internal static void SendKeyPress(ushort virtualKey)
	{
		keybd_event((byte)virtualKey, 0, 0u, UIntPtr.Zero);
		keybd_event((byte)virtualKey, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
	}
}

public class RotationAbility
{
	[JsonIgnore]
	internal int CachedHotbarIndex { get; set; } = -1;

	[JsonIgnore]
	internal uint? InvokeBar { get; set; }

	[JsonIgnore]
	internal uint? InvokeSlot { get; set; }

	public string Name { get; set; }


	public int VirtualKey { get; set; }

	public string KeyLabel { get; set; }

	public uint? CommandValue { get; set; }

	public uint? ReferenceDid { get; set; }

	public bool Autocast { get; set; } = false;

	public bool BuffOnMissing { get; set; } = false;

	public long CooldownMs { get; set; } = 0L;

	// Emergency self-heal trigger: fire when own HP percent is at or below this.
	// CooldownMs used to hold this value; it is still read as a fallback.
	public int SelfHpThreshold { get; set; } = 0;

	public long BuffDurationMs { get; set; } = 0L;

	// Captured effect DIDs (0x70xxxxxx) that count as this buff being present.
	// Filled from the tracker when the game reports the effect; matching never
	// uses the name.
	public List<uint> EffectDids { get; set; } = new List<uint>();

	public int DurationMinutes { get; set; } = 0;

	public int DurationSeconds { get; set; } = 0;

	public DateTime LastFired { get; set; } = DateTime.MinValue;

	// Time of the last cast the game actually accepted (hotbar use event or
	// a landed-press check). A press that the game swallowed does not update
	// this, so the HUD cooldown can tell a real cast from a wasted press.
	[JsonIgnore]
	public DateTime LastConfirmedCastUtc { get; set; } = DateTime.MinValue;

	public uint CooldownTimerDid1 { get; set; }

	public uint CooldownTimerDid2 { get; set; }

	public uint CooldownTimerDid3 { get; set; }

	public int School { get; set; } = 0;

	public int SPCost { get; set; } = 0;

	public int PartyCountThreshold { get; set; } = 0;

	public string HealScope { get; set; } = "Both";

	public uint ToggleStatePropertyDid { get; set; }

	public string ToggleExpectedValue { get; set; } = "1";

	public bool RequiresTarget { get; set; } = false;


	// Buff scope: "Self", "Party" (other party members only) or "Both".
	public string BuffScope { get; set; } = "Self";

	public int MinNearbyEnemies { get; set; } = 0;

	public int TargetHpThreshold { get; set; } = 0;

	public int PartyHpThreshold { get; set; } = 0;

	public int MinSpThreshold { get; set; } = 0;


	public uint RequiredBuffDid { get; set; }

	public uint RequiredDebuffOnTargetDid { get; set; }


	/// <summary>
	/// Whether this ability may be used when the current target is a champion.
	/// "Any" = no restriction (default, matches old behaviour), "Champions
	/// only" = fires only on champions, "Skip champions" = never fires on a
	/// champion.
	/// </summary>
	public string ChampionFilter { get; set; } = "Any";

	// Max activations per rest from Action_Action_m_MaxActivationsEquation
	// (0x10001D29). 0 = no limit. Filled from game data at first run.
	public int UsesPerRest { get; set; } = 0;

	// Activations used since the last zone change, portal exit or shrine.
	[JsonIgnore]
	public int UsesThisRest { get; set; } = 0;
}
public class RotationConfig
{
	public int TriggerKey { get; set; } = 2;

	public int TriggerKey2 { get; set; } = 0;

	public int BuffTriggerKey { get; set; } = 0;


	public int PressDelayMs { get; set; } = 200;

	public int BuffPressDelayMs { get; set; } = 200;

	public int PauseToggleKey { get; set; } = 0;

	public int MinFireIntervalMs { get; set; } = 300;

	public bool AutocastRotationOnTarget { get; set; } = false;

	public bool MeleeRangeEnabled { get; set; } = false;

	public bool BuffDisablePublic { get; set; } = false;

	public bool EmergencyPartyHeal { get; set; } = false;

	public double HealRange { get; set; } = 40.0;

	public bool SkipWhileMounted { get; set; } = true;

	public bool BuffDisableWilderness { get; set; } = false;

	public Dictionary<string, bool> ReloadToggleStates { get; set; } = new Dictionary<string, bool>();

	public Dictionary<string, int> ToggleKeyBindings { get; set; } = new Dictionary<string, int>();

	public bool SmartOrder { get; set; } = false;

	public bool AutoAttackEnabled { get; set; } = false;



	public bool HudEnabled { get; set; } = false;

	public int HudX { get; set; } = -1;

	public int HudY { get; set; } = -1;

	public bool HudShowPaused { get; set; } = true;

	public bool HudShowTarget { get; set; } = true;

	public bool HudShowCooldowns { get; set; } = true;

	public bool HudShowToggles { get; set; } = true;

	public bool HudShowBuffs { get; set; } = true;

	public bool HudShowModeButtons { get; set; } = true;

	/// <summary>
	/// Which ability list the rotation uses: "Casual" (the Rotation list) or
	/// "Nuke" (the NukeRotation list). The HUD mode buttons switch this.
	/// </summary>
	public string RotationMode { get; set; } = "Casual";

	public bool AutoTargetFurthestEnemy { get; set; } = false;

	public bool AutoTargetClosestEnemy { get; set; } = false;

	/// <summary>
	/// When auto-targeting, pick a champion over a normal monster if one is in
	/// range. Only has any effect while auto-targeting is switched on.
	/// </summary>
	public bool PreferChampionTargets { get; set; } = true;

	/// <summary>
	/// Improved Precise Shot mode. Auto-target picks the visible enemy that
	/// has the most other enemies lined up between you and it, so the shot
	/// passes through as many bodies as possible before it stops.
	/// </summary>
	public bool ImprovedPreciseShot { get; set; } = false;

	public float AutoTargetMaxRange { get; set; } = 200f;

	public float ClusterRadius { get; set; } = 10f;

	public int AoeThreshold { get; set; } = 2;


	// Diagnostic: draws the Near-count radius ring and counted-enemy markers
	// in the 3D world. Off by default; purely visual, changes no behaviour.
	public bool ShowNearRadiusDebug { get; set; } = false;

	// Radius (game units) used by the "Near" (MinNearbyEnemies) gate when
	// counting enemies. 6u is about the reach of an AoE; tunable.
	// Obsolete: press spacing is no longer user-configurable. Kept only so old
	// saved settings files still load cleanly.

	public float NearRadiusUnits { get; set; } = 6f;

public List<uint> EnabledZoneDids { get; set; } = new List<uint>();

	public string CharacterName { get; set; } = null;





	public static RotationConfig Load(string path)
	{
		try
		{
			if (File.Exists(path))
			{
				string json = File.ReadAllText(path);
				return JsonSerializer.Deserialize<RotationConfig>(json) ?? new RotationConfig();
			}
		}
		catch (Exception ex)
		{
			RotationConfigLog?.Invoke("RotationConfig.Load failed for '" + path + "': " + ex);
		}
		return new RotationConfig();
	}

	public void Save(string path)
	{
		try
		{
			string contents = JsonSerializer.Serialize(this, new JsonSerializerOptions
			{
				WriteIndented = true
			});
			RotationHelperPlugin.WriteAllTextAtomic(path, contents);
		}
		catch (Exception ex)
		{
			RotationConfigLog?.Invoke("RotationConfig.Save failed for '" + path + "': " + ex);
		}
	}

	internal static Action<string> RotationConfigLog;
}
[VoK.Sdk.PluginId("b1c2d3e4-f5a6-7890-1234-56789abcdef0")]
[VoK.Sdk.PluginName("RotationHelper")]
[VoK.Sdk.PluginIcon("Icon.png")]
public class RotationHelperPlugin : IPlugin, IDisposable
{
	internal static readonly Guid PluginGuid = new Guid("B1C2D3E4-F5A6-7890-1234-56789ABCDEF0");
	// Start hidden. The toolbar icon opens the window when the user asks for it.
	public bool WindowVisible { get; set; } = false;

	internal bool _showConfigWindow;
	private ImGuiConfigWindow _configWindow;
	internal HudImGui _hudImGui;

	private byte[] _toolbarImageCache;

	public byte[] ToolbarImage
	{
		get
		{
			if (_toolbarImageCache != null)
			{
				return _toolbarImageCache;
			}
			try
			{
				using Stream stream = typeof(RotationHelperPlugin).Assembly.GetManifestResourceStream("Icon.png");
				if (stream == null)
				{
					_toolbarImageCache = Array.Empty<byte>();
				}
				else
				{
					using MemoryStream memoryStream = new MemoryStream();
					stream.CopyTo(memoryStream);
					_toolbarImageCache = memoryStream.ToArray();
				}
			}
			catch
			{
				_toolbarImageCache = Array.Empty<byte>();
			}
			return _toolbarImageCache;
		}
	}

	public void ClientFrameStep()
	{
		// DH5-PORT: cached entity refresh. The full entity list hydration is
		// expensive, so it is refreshed on a fixed interval instead of every
		// client frame. Character/selection are cheap and stay per-frame.
		if (_gameDataProvider == null) return;
		try
		{
			_currentEntity = _gameDataProvider.GetCurrentCharacterAsync().ConfigureAwait(false).GetAwaiter().GetResult();
			_selectedObject = _gameDataProvider.GetSelectedObjectAsync().ConfigureAwait(false).GetAwaiter().GetResult();
			long nowTicks = Environment.TickCount64;
			if (nowTicks - _lastEntityRefreshTicks >= EntityRefreshIntervalMs)
			{
				_lastEntityRefreshTicks = nowTicks;
				_entities = _gameDataProvider.GetEntitiesAsync().ConfigureAwait(false).GetAwaiter().GetResult();
			}
		}
catch { }
					BuffManager?.UpdateCache(_currentEntity, _selectedObject, _entities);
	}

	public void ImGui_Render()
	{
		if (_gameDataProvider == null) return;

		// The toolbar icon toggles WindowVisible. The HUD is independent of the
		// toolbar toggle (governed by HudEnabled); the "main" config window
		// follows WindowVisible so the toolbar icon opens/closes it.
		try
		{
			if (_hudImGui == null) _hudImGui = new HudImGui(this);
			if (_config != null && _config.HudEnabled) _hudImGui.Render();
		}
		catch (Exception ex) { Log("HUD render failed: " + ex.Message); }

		_showConfigWindow = WindowVisible;
		try
		{
			if (_showConfigWindow)
			{
				if (_configWindow == null) _configWindow = new ImGuiConfigWindow(this);
				_configWindow.Render();
			}
		}
		catch (Exception ex) { Log("Config render failed: " + ex.Message); }

		// Diagnostic world overlay: draws the Near-count radius ring and marks
		// the counted enemies. Off by default (config.ShowNearRadiusDebug).
		RenderNearRadiusDebug();
	}

	/// <summary>
	/// DH contract: called on the render thread when the host asks the plugin to
	/// restore its UI to a default layout. We reset the HUD to its default docked
	/// position and re-show the main window. Return true = handled.
	/// </summary>
	public bool ResetUi()
	{
		try
		{
			RotationConfig config = _config;
			if (config != null)
			{
				config.HudX = -1;
				config.HudY = -1;
			}
			WindowVisible = true;
			_showConfigWindow = true;
		}
		catch (Exception ex) { Log("ResetUi failed: " + ex.Message); }
		return true;
	}

	// Diagnostic overlay: a thin ring on the ground at the Near-count radius,
	// centred on the same anchor CountNearbyEnemies uses, plus a small marker
	// over every enemy that the gate actually counts. Purely visual.
	private void RenderNearRadiusDebug()
	{
		try
		{
			RotationConfig config = _config;
			if (config == null || !config.ShowNearRadiusDebug || _gameDataProvider == null)
			{
				return;
			}
			// NOTE: deliberately do NOT gate on IsWorldDrawAvailable here.
			// That flag only latches after DH has seen a world-draw submission,
			// so returning early on false meant the ring could never appear
			// until some *other* source (a cast, another plugin) submitted
			// geometry first. Per the SDK docs, submitting anyway is safe: the
			// geometry is simply drawn without correct occlusion until the
			// depth buffer is validated, and submitting is what flips the flag.
			IEntity current = _currentEntity;
			IEntity anchor = GetNearbyCountAnchor(current);
			Vector3? anchorPos = GetEntityWorldPosition(anchor);
			if (anchorPos == null || !anchorPos.HasValue)
			{
				return;
			}
			float radius = (float)NearbyEnemyCountRadius;
			Vector3 center = anchorPos.Value;
			List<WorldDrawVertex> verts = new List<WorldDrawVertex>(256);
			List<int> indices = new List<int>(384);

			// Ring: flat N-gon band of thin quads lying on the ground.
			const int segments = 64;
			float band = 0.05f;
			uint ringColor = 0x60FFD080u; // packed AABBGGRR: soft cyan, ~37% alpha
			for (int i = 0; i < segments; i++)
			{
				float a0 = (float)(Math.PI * 2.0 * i / segments);
				float a1 = (float)(Math.PI * 2.0 * (i + 1) / segments);
				float c0 = (float)Math.Cos(a0);
				float s0 = (float)Math.Sin(a0);
				float c1 = (float)Math.Cos(a1);
				float s1 = (float)Math.Sin(a1);
				int baseIdx = verts.Count;
				verts.Add(new WorldDrawVertex(new Vector3(center.X + c0 * (radius - band), center.Y + s0 * (radius - band), center.Z + 0.05f), ringColor));
				verts.Add(new WorldDrawVertex(new Vector3(center.X + c0 * (radius + band), center.Y + s0 * (radius + band), center.Z + 0.05f), ringColor));
				verts.Add(new WorldDrawVertex(new Vector3(center.X + c1 * (radius + band), center.Y + s1 * (radius + band), center.Z + 0.05f), ringColor));
				verts.Add(new WorldDrawVertex(new Vector3(center.X + c1 * (radius - band), center.Y + s1 * (radius - band), center.Z + 0.05f), ringColor));
				indices.Add(baseIdx);
				indices.Add(baseIdx + 1);
				indices.Add(baseIdx + 2);
				indices.Add(baseIdx);
				indices.Add(baseIdx + 2);
				indices.Add(baseIdx + 3);
			}

			// Markers over every enemy the gate counts, mirroring CountNearbyEnemies.
			// Flat green discs under each counted enemy's feet; the anchor gets its
			// own disc in the same style.
			uint countedColor = 0x7000FF40u; // packed AABBGGRR: green, ~44% alpha
			AddNearRadiusMarker(verts, indices, center, 1.4f, countedColor);
			IReadOnlyList<IEntity> snapshot = GetEntitiesSnapshot();
			if (snapshot != null)
			{
				HashSet<ulong> seen = new HashSet<ulong>();
				ulong anchorId = anchor.InstanceId;
				foreach (IEntity item in snapshot)
				{
					if (item == null)
					{
						continue;
					}
					if (item.InstanceId != 0UL && !seen.Add(item.InstanceId))
					{
						continue;
					}
					if (anchorId != 0UL && item.InstanceId == anchorId)
					{
						continue;
					}
					if (!IsCountedEnemy(item))
					{
						continue;
					}
					Vector3? pos = GetEntityWorldPosition(item);
					if (!pos.HasValue || Distance(center, pos.Value) > NearbyEnemyCountRadius)
					{
						continue;
					}
					AddNearRadiusMarker(verts, indices, pos.Value, 0.9f, countedColor);
				}
			}

			if (verts.Count > 0 && indices.Count > 0)
			{
				_gameDataProvider.SubmitColoredWorldTriangles(verts.ToArray(), indices.ToArray(), WorldDrawDepthMode.Occluded);
			}
		}
		catch (Exception ex) { Log("RenderNearRadiusDebug failed: " + ex.Message); }
	}

	// Appends a flat, ground-hugging disc (annulus band) centred on the given
	// world position. Lies in the XY plane so it reads as a clean circle on the
	// floor rather than a raised/blocky marker.
	private static void AddNearRadiusMarker(List<WorldDrawVertex> verts, List<int> indices, Vector3 pos, float size, uint color)
	{
		const int seg = 20;
		float z = pos.Z + 0.05f;
		float inner = size * 0.72f;
		for (int i = 0; i < seg; i++)
		{
			float a0 = (float)(Math.PI * 2.0 * i / seg);
			float a1 = (float)(Math.PI * 2.0 * (i + 1) / seg);
			float c0 = (float)Math.Cos(a0);
			float s0 = (float)Math.Sin(a0);
			float c1 = (float)Math.Cos(a1);
			float s1 = (float)Math.Sin(a1);
			int b = verts.Count;
			verts.Add(new WorldDrawVertex(new Vector3(pos.X + c0 * inner, pos.Y + s0 * inner, z), color));
			verts.Add(new WorldDrawVertex(new Vector3(pos.X + c0 * size, pos.Y + s0 * size, z), color));
			verts.Add(new WorldDrawVertex(new Vector3(pos.X + c1 * size, pos.Y + s1 * size, z), color));
			verts.Add(new WorldDrawVertex(new Vector3(pos.X + c1 * inner, pos.Y + s1 * inner, z), color));
			indices.Add(b);
			indices.Add(b + 1);
			indices.Add(b + 2);
			indices.Add(b);
			indices.Add(b + 2);
			indices.Add(b + 3);
		}
	}

	public void Dispose()
	{
		Terminate();
	}


	internal static readonly string AppDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RotationHelper");

	internal IDdoGameDataProvider _gameDataProvider;
	internal IDdoEventProvider _eventProvider;
	internal IEntity _currentEntity;
	internal IEntity _selectedObject;
	internal IReadOnlyList<IEntity> _entities = Array.Empty<IEntity>();

	private volatile bool _progressActive;

	internal volatile RotationConfig _config;

	internal string _pluginFolder;

	internal bool _isRunning;

	internal bool _buffIsRunning;

	private CancellationTokenSource _rotationCts;

	private bool _triggerWasHeld;

	private CancellationTokenSource _buffCts;

	private bool _buffTriggerWasHeld;

	private bool _paused;

	private bool _pauseWasHeld;

	private object _lock = new object();

	private System.Threading.Timer _pollTimer;

	private System.Threading.Timer _autocastTimer;

	private System.Threading.Timer _refreshTimer;

	private int _autocastTickRunning;

	internal GameDataCache GameCache = new GameDataCache();

	private DateTime _lastFireTime = DateTime.MinValue;

	private int _rotationIndex;

	private DateTime _lastAutoAttackCheck = DateTime.MinValue;

	private DateTime _lastManualAutoAttackToggle = DateTime.MinValue;

	private DateTime? _lastAutoAttackToggleTime;

	private IHotbarSlot _cachedAttackSlot;

	private int _cachedAttackSlotIndex = -1;

	private bool _autoAttackWasFiredThisZone;

	private const int EntityRefreshIntervalMs = 200;
	private long _lastEntityRefreshTicks;
	private DateTime _lastAutoTargetCheck = DateTime.MinValue;
	private DateTime _lastNearbyLogTime = DateTime.MinValue;
	private DateTime _lastNearbyOkLogTime = DateTime.MinValue;
	private DateTime _lastEmergencyLogTime = DateTime.MinValue;
	private DateTime _lastCooldownStaleLogTime = DateTime.MinValue;
	private DateTime _lastPartyHealScanLogTime = DateTime.MinValue;
	private DateTime _lastNoTargetLogTime = DateTime.MinValue;
	private DateTime _lastNonCombatHoldLogTime = DateTime.MinValue;
	private DateTime _lastAutoTargetDiagLogTime = DateTime.MinValue;
	private DateTime _lastChampionFilterLogTime = DateTime.MinValue;
	private DateTime _lastTargetHpLogTime = DateTime.MinValue;

	private ulong? _pendingEmergencyTargetId;

	// Last emergency party heal fired, and members the game just refused to
	// heal ("blocked"). A refused heal is retried after a short pause instead
	// of every tick, which used to spam Close Wounds with no effect.
	private ulong _lastEmergencyHealTargetId;
	private DateTime _lastEmergencyHealFireUtc = DateTime.MinValue;
	private readonly Dictionary<ulong, DateTime> _partyHealBlockedUntil = new Dictionary<ulong, DateTime>();

	// Member entity snapshots go stale (HP freezes). Refresh them at most
	// twice a second so the party heal reads live HP, not an old value.
	private readonly Dictionary<ulong, DateTime> _memberEntityRefreshUtc = new Dictionary<ulong, DateTime>();

	private RotationAbility _pendingEmergencyAbility;

	private ulong? _pendingTargetRevertId;

	private DateTime _pendingTargetRevertTime = DateTime.MinValue;

	private ulong? _pendingBuffTargetId;

	private RotationAbility _pendingBuffAbility;

	private ulong? _pendingBuffRevertId;

	private static readonly HashSet<uint> _enrichedDid = new HashSet<uint>();

	private static readonly object _enrichLock = new object();

	private int _autoBuffIndex;

	private DateTime _lastBuffFireTime = DateTime.MinValue;
	// Last time the buff loop itself cast an "on-missing" buff, by buff name.
	private readonly ConcurrentDictionary<string, DateTime> _buffLoopCastUtc = new ConcurrentDictionary<string, DateTime>();
	private readonly ConcurrentDictionary<string, DateTime> _buffStateLogUtc = new ConcurrentDictionary<string, DateTime>();

	private int _logCount;

	internal List<RotationAbility> Rotation = new List<RotationAbility>();

	// Second list, used when the mode is "Nuke". Both lists are saved in the
	// character profile: <stem>-rotation.json and <stem>-nuke.json.
	internal List<RotationAbility> NukeRotation = new List<RotationAbility>();

	internal bool IsNukeMode => string.Equals(_config?.RotationMode, "Nuke", StringComparison.OrdinalIgnoreCase);

	internal List<RotationAbility> ActiveRotation => IsNukeMode ? NukeRotation : Rotation;

	internal void SetRotationMode(string mode)
	{
		if (_config == null)
		{
			return;
		}
		string next = string.Equals(mode, "Nuke", StringComparison.OrdinalIgnoreCase) ? "Nuke" : "Casual";
		if (string.Equals(_config.RotationMode, next, StringComparison.OrdinalIgnoreCase))
		{
			return;
		}
		_config.RotationMode = next;
		SaveConfig();
		Log($"ROTATION MODE -> {next} ({ActiveRotation.Count} abilities)");
	}

	internal List<RotationAbility> BuffOrder = new List<RotationAbility>();

	internal List<RotationAbility> Emergency = new List<RotationAbility>();

	internal List<RotationAbility> ToggleBuffs = new List<RotationAbility>();

	internal readonly HashSet<uint> _sessionToggleFired = new HashSet<uint>();

	internal DateTime _lastHotbarUsageTime = DateTime.MinValue;

	internal DateTime _lastMapChangeTime = DateTime.MinValue;
	// True while the game is on a loading screen (portal space).
	private volatile bool _inPortalSpace;
	// Set when the game says there are not enough spell points. SP-costing
	// abilities are skipped for a few seconds (other abilities still fire).
	private DateTime _spBlockedUntilUtc = DateTime.MinValue;
	private bool _usesPerRestPrefillDone;
	private DateTime _spellbookRefreshUtc = DateTime.MinValue;
	private HashSet<uint> _knownSpells = new HashSet<uint>();
	private HashSet<uint> _preparedSpells = new HashSet<uint>();
	private readonly HashSet<uint> _preparedWarned = new HashSet<uint>();
	private readonly HashSet<uint> _usesWarned = new HashSet<uint>();
	// Last area DID DH reported. DH raises OnMapAreaChange again and again for
	// the same area, so this is what distinguishes a real zone change from a
	// repeat raise.
	internal uint _lastAreaDid = 0u;

	// The game tells us every time it actually accepts a hotbar activation.
	// That is a real signal ("this cast happened") instead of a cooldown guess,
	// so it is used to space presses without waiting out an invented number.
	private DateTime _lastHotbarUsageUtc = DateTime.MinValue;
	// When this plugin last actually pressed a rotation ability's hotbar slot.
	// Used together with _lastHotbarUsageUtc to space presses out to roughly the
	// game's own global recast instead of hammering it.
	private const double RotationPressGapMs = 300.0;

	// Press verification. InvokeHotbar only queues a request that the game
	// carries out on a later frame, so pressing again while one is still
	// pending can replace it and the cast never happens. After every press the
	// plugin therefore watches that ability's own cooldown timer: if it starts
	// counting down, the cast really happened; if nothing changes, the press
	// was thrown away. The gap between presses then tunes itself to whatever
	// the game is actually accepting.
	private RotationAbility _pendingPressAbility = null;
	private DateTime _pendingPressUtc = DateTime.MinValue;
	private double _pendingPressBaseRemaining = 0.0;
	private double _adaptivePressGapMs = 300.0;
	private int _pressLandedCount = 0;
	private int _pressDroppedCount = 0;
	private DateTime _lastPressStatsUtc = DateTime.MinValue;
	private DateTime _lastRotationFireUtc = DateTime.MinValue;
	// Target-level cast refusal memory. The client refuses a cast when a closed
	// door or wall blocks the target (or it is out of range) and the press is
	// reported as dropped. Two refusals in a row on the same target make
	// auto-target skip that target for a few seconds.
	private ulong _pendingPressTargetId = 0UL;
	private string _pendingPressTargetName = "";
	// Target of the last ability press. The game's "is blocked" message can
	// arrive after the target was lost or deselected; this tells us which mob
	// the refused cast was aimed at.
	private ulong _lastAttackTargetId = 0UL;
	private DateTime _lastAttackTargetUtc = DateTime.MinValue;
	private DateTime _lastDeselectUtc = DateTime.MinValue;
	private bool _lastSelectedBlocked;
	internal bool SelectedTargetBlocked => _lastSelectedBlocked;
	// Manual selection: any enemy the player selects with a click is held to
	// the full rotation. The player can see that mob, so no target gate (map
	// check, blocked list, alert, no-damage, action result) applies to it.
	private ulong _manualTargetId = 0UL;
	private ulong _lastSeenSelectionId = 0UL;
	private ulong _pluginSelectId = 0UL;
	private DateTime _pluginSelectUtc = DateTime.MinValue;
	private readonly Dictionary<ulong, int> _targetDropCount = new Dictionary<ulong, int>();
	private readonly Dictionary<ulong, DateTime> _targetDropLastUtc = new Dictionary<ulong, DateTime>();
	private readonly Dictionary<ulong, DateTime> _blockedTargetUntilUtc = new Dictionary<ulong, DateTime>();
	// Targets the game called blocked by a wall/door. These stay skipped only
	// while the player and the target stay where they were when the message
	// came. As soon as either moves, the target is checked again (the map
	// check decides, and a cast can confirm). The cap is only a safety net.
	private readonly Dictionary<ulong, (DateTime Until, Vector3 PlayerPos, Vector3 TargetPos)> _alertHoldBlocked = new Dictionary<ulong, (DateTime, Vector3, Vector3)>();
	private const float AlertHoldTargetMove = 3.0f;
	private DateTime _lastBlockedTargetLogUtc = DateTime.MinValue;
	private const int TargetBlockDropThreshold = 2;
	private const double TargetBlockSeconds = 4.0;
	private const double AlertBlockSeconds = 5.0;
	// A target whose hit points do not drop while our casts land on it is not
	// being hit (for example a shot into a hill crest the game blocks without
	// a message). Skip it for a short time so auto-target moves on.
	private const double TargetNoDamageSeconds = 6.0;
	private const int TargetNoDamageMinLanded = 3;
	private const double TargetNoDamageBlockSeconds = 8.0;
	private ulong _hpWatchTargetId = 0UL;
	private int _hpWatchHp = int.MinValue;
	private DateTime _hpWatchSinceUtc = DateTime.MinValue;
	private int _hpWatchLanded = 0;
	// The client publishes its last action and that action's result on the
	// character. 268442228 changes with every action; 268442400 is the result
	// (3 accepted, 2 failed, 1 interrupted). This catches a shot the game
	// refused without showing a message (same probe as DdoAssistant/
	// PlatinumHireling CastOutcome).
	private const uint ActionCurrentDid = 268442228u;
	private const uint ActionResultDid = 268442400u;
	private const double ActionOutcomeWindowSeconds = 2.5;
	private ulong _outcomeTargetId = 0UL;
	private string _outcomeTargetName = "";
	private DateTime _outcomeAtUtc = DateTime.MinValue;
	private int _outcomeSeq = -1;
	private bool _outcomeSettled = true;
	// HUD cast confirmation. Recent presses are kept so a slow cast cannot lose
	// its match when the next ability is pressed first.
	private sealed class PendingCastPress
	{
		public RotationAbility Ability;
		public DateTime Utc;
		public long SeenLastDid;
	}

	private readonly List<PendingCastPress> _castPresses = new List<PendingCastPress>();
	private readonly object _castPressLock = new object();
	private long _lastSeenActionDid = 0L;
	private DateTime _lastDoorDumpTime = DateTime.MinValue;
	private readonly Dictionary<ulong, DateTime> _doorDumpTimes = new Dictionary<ulong, DateTime>();
	private readonly object _blockedTargetLock = new object();
	// AI_WaitingForEntrance (0x10000882): set while a monster's AI is waiting
	// for the player to enter its area (for example behind a closed door).

	// Learned per-ability cooldown state, read straight from the ability's own
	// timer property. See AbilityTimerSaysCooling.
	private sealed class AbilityTimerState
	{
		public bool Cooling;
		public DateTime CoolingSinceUtc = DateTime.MinValue;
	}

	private readonly System.Collections.Generic.Dictionary<uint, AbilityTimerState> _abilityTimerStates = new System.Collections.Generic.Dictionary<uint, AbilityTimerState>();

	private DateTime _lastCharacterCheckTime = DateTime.MinValue;

	internal DateTime? _lastSuccessfulTick = null;

	internal readonly Dictionary<uint, string> _didNameCache = new Dictionary<uint, string>();

	internal readonly Dictionary<string, uint> _nameCmdMap = new Dictionary<string, uint>();

	private readonly object _partyBuffLock = new object();
	private readonly Dictionary<string, DateTime> _lastPartyBuffTime = new Dictionary<string, DateTime>();
	private readonly ConcurrentDictionary<string, DateTime> _buffRetryAfterUtc = new ConcurrentDictionary<string, DateTime>();
	private readonly ConcurrentDictionary<string, int> _buffFailCount = new ConcurrentDictionary<string, int>();
	private readonly ConcurrentDictionary<string, DateTime> _buffFailLogUtc = new ConcurrentDictionary<string, DateTime>();
	private readonly ConcurrentDictionary<ulong, byte> _seenPartyMembers = new ConcurrentDictionary<ulong, byte>();
	private ulong _lastPartyBuffQuestDid;
	private bool _partyBuffQuestInit;

	internal readonly HashSet<uint> _knownZoneDids = new HashSet<uint>();

	private static readonly Dictionary<string, (uint Did, string ExpectedValue)> ToggleStatePropertyMap = new Dictionary<string, (uint, string)>(StringComparer.OrdinalIgnoreCase)
	{
		{
			"attack",
			(268484148u, "1")
		},
		{
			"power attack",
			(268442956u, "1")
		},
		{
			"combat expertise",
			(268442960u, "1")
		},
		{
			"rune arm use",
			(268450261u, "1")
		},
		{
			"archer's focus",
			(268450900u, "1")
		},
		{
			"aura of courage",
			(268450920u, "1")
		},
		{
			"aura of menace",
			(268450905u, "1")
		},
		{
			"heavy draw",
			(268450261u, "1")
		},
		{
			"displacement",
			(268467632u, "1")
		},
		{
			"meditation of war",
			(268467080u, "1")
		}
	};

	private const string DatApiBase = "http://localhost:5138";

	internal static readonly string[] ReloadToggleNames = new string[80]
	{
		"AutoAttack", "RuneArmUse", "UseFlameGeneration", "ArchersFocus", "CelestialSpirit", "AuraOfCourage", "AuraOfMenace", "ChannelTheAbyss", "ShiningThrough", "ImprovedPreciseShot",
		"ThornBlade", "ThornBladeDualWield", "VistaniFortune", "HitTheStreets", "DiplomaticImmunity", "LesserDeathAura", "DeathAura", "EmbraceTheVoid", "HeavyDraw", "KnightsTransformation",
		"PowerInChaos", "WeaponAttachment", "ShieldConstruct", "WardingConstruct", "RegenerationConstruct", "ChildOfSummer", "ElderOfWinter", "AutumnWinds", "Displacement", "MeditationOfWar",
		"Swashbuckling", "BardicInspiration", "SkaldicRage", "Boast", "DivineEnergyResistance", "ShadowShrouding", "WardOfShadow", "AmaunatorsFlames", "BlessingOfSilvanus", "PositiveEnergyAura",
		"Martyrdom", "ReactiveHealing", "DivineIntervention", "ShieldOfCondemnation", "AscendancyShineBright", "ArchonsFury", "FvSAuraOfMenace", "SummonArchon", "EternalDefender", "Frenzy",
		"DeathFrenzy", "BloodTribute", "StormsEye", "ImbueWithShadow", "SpiderCultMask", "FocusingChant", "EverythingIsNothing", "AskQuestionsFirst", "RazorclawRage", "BeasthideRage",
		"WildhuntRage", "RageOfTheBeast", "BarbariansRage", "EmbraceDeath", "PrimalScream", "MagicFang", "HarrowingPack", "RisingFury", "ElementalToughness", "Roar",
		"AnimalGrowth", "TenaciousPack", "UnyieldingPack", "ShiftingPack", "BodyOfTheSun", "HasteSpells", "HasteClickies", "HastePots", "HasteScrolls", "EnableEquipmentControl"
	};

	// Clock property (seconds) the cooldown timers are compared against.
	// The old value 0x10001DCF is not a clock at all: it never advances, so
	// every cooldown read either looked permanently expired or permanently
	// active. 0x10002777 is DdoProperty.Time_CurrentTotalInGameTime.
	private static uint GameTimeDid = 268445559u;

	// Whether the value above has actually been seen to advance. When it has
	// not, cooldowns cannot be read from the game and the per-ability CD(s)
	// value has to be used instead.
	private static double _lastObservedGameTime = double.NaN;

	// Anchored copy of the game clock: a clock value we have seen plus the wall
	// time it was seen at. The game clock advances with real time, so this is
	// enough to convert a timer timestamp into "seconds from now".
	private static double _gameClockAnchorValue = 0.0;
	private static DateTime _gameClockAnchorUtc = DateTime.MinValue;
	private static bool _gameClockTrusted = false;
	private static DateTime _lastClockAdvanceUtc = DateTime.MinValue;
	private static DateTime _lastClockSampleUtc = DateTime.MinValue;
	private static bool _lastClockSampleTrusted = false;

	// Flip to true only when debugging cooldown timing; leaving it on floods
	// cdiag.log (~200 lines/sec) because the check runs every autocast tick.
	private static readonly bool CooldownDiagEnabled = false;

	private static readonly Dictionary<string, long> BuffDurationTable = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
	{
		{ "Personal Augmentation: Insightful Damage", 1140000L },
		{ "Greater Elemental Weapons", 1140000L },
		{ "Armor of Speed", 288000L },
		{ "Ram's Might", 1140000L },
		{ "Inexorable Advance", 30000L },
		{ "Know the Angles", 60000L },
		{ "Memento: Reaper's Strike", 30000L },
		{ "Greater Heroism", 1200000L },
		{ "Mass Freedom of Movement", 1200000L },
		{ "Death Ward", 1200000L },
		{ "Protection from Evil", 60000L },
		{ "Protection from Energy", 60000L },
		{ "Resist Energy", 60000L },
		{ "Haste", 30000L },
		{ "Blur", 300000L },
		{ "Displacement", 30000L },
		{ "Invisibility", 300000L },
		{ "Greater Invisibility", 30000L },
		{ "Shield", 30000L },
		{ "Nightshield", 30000L },
		{ "Jump", 300000L },
		{ "Tumble", 300000L },
		{ "Expeditious Retreat", 30000L },
		{ "Longstrider", 3600000L },
		{ "Merfolk's Blessing", 3600000L },
		{ "Water Breathing", 3600000L },
		{ "Rage", 30000L },
		{ "Haste Boost", 20000L },
		{ "Power Attack", 300000L },
		{ "Combat Expertise", 60000L },
		{ "Stoneskin", 600000L },
		{ "Barkskin", 600000L },
		{ "Mage Armor", 3600000L },
		{ "Ghostly", 300000L },
		{ "True Seeing", 300000L },
		{ "Freedom of Movement", 60000L },
		{ "Spell Resistance", 300000L },
		{ "Remove Curse", 30000L },
		{ "Remove Disease", 30000L },
		{ "Neutralize Poison", 30000L },
		{ "Bardic Inspiration", 600000L },
		{ "Heroism", 600000L },
		{ "Good Hope", 60000L },
		{ "Prayer", 60000L },
		{ "Recitation", 60000L },
		{ "Aid", 60000L },
		{ "Bless", 600000L },
		{ "Favor of the Aurum", 3600000L },
		{ "Alchemical Intellect", 60000L },
		{ "Alchemical Wisdom", 60000L },
		{ "Owl's Wisdom", 60000L },
		{ "Eagle's Splendor", 60000L },
		{ "Bear's Endurance", 60000L },
		{ "Bull's Strength", 60000L },
		{ "Cat's Grace", 60000L },
		{ "Fox's Cunning", 60000L },
		{ "Mass Haste", 30000L },
		{ "Mass Invisibility", 30000L },
		{ "Mass Death Ward", 1200000L },
		{ "Mass Protection from Evil", 60000L },
		{ "Mass Protection from Energy", 60000L },
		{ "Mass Resist Energy", 60000L },
		{ "Negative Energy Barrier", 30000L },
		{ "Lesser Death Aura", 30000L },
		{ "Death Aura", 30000L },
		{ "Fire Shield", 30000L },
		{ "Protection from Acid", 60000L },
		{ "Protection from Cold", 60000L },
		{ "Protection from Electricity", 60000L },
		{ "Protection from Fire", 60000L },
		{ "Protection from Sonic", 60000L },
		{ "Resist Acid", 60000L },
		{ "Resist Cold", 60000L },
		{ "Resist Electricity", 60000L },
		{ "Resist Fire", 60000L },
		{ "Resist Sonic", 60000L },
		{ "Convalescence", 60000L },
		{ "False Life", 3600000L },
		{ "Lesser Death Ward", 1200000L }
	};

	private readonly Dictionary<uint, (double remainingSec, DateTime readTime, double gameTimeAtRead)> _cooldownCache = new Dictionary<uint, (double, DateTime, double)>();

	private readonly object _cacheLock = new object();

	private static readonly object _logLock = new object();

	private int _logCallCount;

	internal BuffManager BuffManager { get; private set; }

	public IDdoGameDataProvider GameDataProvider => _gameDataProvider;

	public bool IsRunning => _isRunning;

	public bool BuffIsRunning => _buffIsRunning;

	internal bool IsPaused => _paused;

	public Guid PluginId => PluginGuid;

	public GameId Game => GameId.DDO;

	public string PluginKey => "RotationHelper";

	public string Name => "Rotation Helper";

	public string Description => "Setup skill rotations and cycle through them while holding a key";

	public string Author => "Rotation Helper";

	public Version Version => new Version(1, 0, 0, 0);

	private static string PartyBuffKey(uint refDid, ulong memberId, string abilityName)
	{
		return $"{refDid}|{memberId}|{abilityName}";
	}

	// Party timers are shared by the autocast timer, the poll timer and the
	// party/zone event handlers. Every access goes through the lock.
	private void SetPartyBuffTime(string key, DateTime utcNow)
	{
		lock (_partyBuffLock) { _lastPartyBuffTime[key] = utcNow; }
	}

	private bool TryGetPartyBuffTime(string key, out DateTime last)
	{
		lock (_partyBuffLock) { return _lastPartyBuffTime.TryGetValue(key, out last); }
	}

	private void RemovePartyBuffTime(string key)
	{
		lock (_partyBuffLock) { _lastPartyBuffTime.Remove(key); }
	}

	private void ClearPartyBuffTimes()
	{
		lock (_partyBuffLock) { _lastPartyBuffTime.Clear(); }
	}

	private void ClearPartyBuffTimesForMember(ulong memberId)
	{
		string marker = "|" + memberId + "|";
		lock (_partyBuffLock)
		{
			foreach (string key in _lastPartyBuffTime.Keys.Where((string k) => k.Contains(marker)).ToList())
			{
				_lastPartyBuffTime.Remove(key);
			}
		}
	}

	// A failed cast must not retry every 20 ms timer tick. Each failure doubles
	// the wait for that buff, from 3 s up to 30 s (BuffRetryPolicy). Success
	// clears the wait.
	internal bool IsBuffRetryBlocked(string key, DateTime utcNow)
	{
		DateTime retryAfter;
		return _buffRetryAfterUtc.TryGetValue(key, out retryAfter) && utcNow < retryAfter;
	}

	internal void RecordBuffSuccess(string key, DateTime utcNow)
	{
		_buffFailCount.TryRemove(key, out var _);
		_buffRetryAfterUtc.TryRemove(key, out var _);
	}

	internal void RecordBuffFailure(string key, DateTime utcNow, Action<string> log)
	{
		int fails = _buffFailCount.AddOrUpdate(key, 1, (string k, int v) => v + 1);
		double delaySec = BuffRetryPolicy.NextDelaySeconds(fails);
		_buffRetryAfterUtc[key] = utcNow.AddSeconds(delaySec);
		DateTime lastLog;
		if (!_buffFailLogUtc.TryGetValue(key, out lastLog) || (utcNow - lastLog).TotalSeconds >= 5.0)
		{
			_buffFailLogUtc[key] = utcNow;
			log($"BUFF RETRY [{key}] attempt failed ({fails} in a row) — next try in {delaySec:F0}s");
		}
	}

	internal static bool IsKeyDown(int vk)
	{
		bool flag = false;
		if (1 == 0)
		{
		}
		bool flag2 = vk switch
		{
			1073741823 => (NativeMethods.GetAsyncKeyState(1) & 0x8000) != 0 && (NativeMethods.GetAsyncKeyState(2) & 0x8000) != 0, 
			0 => false, 
			_ => (NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0, 
		};
		if (1 == 0)
		{
		}
		bool result = flag2;
		bool flag3 = false;
		return result;
	}

	// World objects that are not enemies: breakables (boxes, barrels),
	// quest pickups (collectables, crests), sockets, chests, doors, traps,
	// levers and similar. The rotation must not fire on them.
	private static bool IsNonCombatObjectType(IEntity entity)
	{
		uint? weenieType = entity?.WeeniePropertyCollection?.GetEnumProperty(287u)?.UInt32Value;
		if (!weenieType.HasValue)
		{
			return false;
		}
		switch ((WeenieType)weenieType.Value)
		{
		case WeenieType.Breakable:
		case WeenieType.Collectable:
		case WeenieType.Chest:
		case WeenieType.Door:
		case WeenieType.Trap:
		case WeenieType.ControlBox:
		case WeenieType.WorldPropertyBox:
		case WeenieType.Enigma:
		case WeenieType.Activator:
		case WeenieType.Waypoint:
		case WeenieType.Restpoint:
		case WeenieType.Henchman:
		case WeenieType.Mount:
		case WeenieType.CosmeticPet:
		case WeenieType.PuzzlePiece:
		case WeenieType.Text:
		case WeenieType.EldritchDevice:
		case WeenieType.BagOfSingletons:
		case WeenieType.GeneratorController:
		case WeenieType.Key:
		case WeenieType.Gem:
		case WeenieType.SoulGem:
		case WeenieType.OnceADayItem:
		case WeenieType.MusicSheet:
		case WeenieType.Contract:
		case WeenieType.Ingredient:
		case WeenieType.Component:
		case WeenieType.Tool:
			return true;
		}
		return false;
	}

	private bool IsHostileOrBreakable(IGameDataProvider gdp)
	{
		IEntity selectedObject = _selectedObject;
		if (selectedObject == null)
		{
			return false;
		}
		if (selectedObject.IsDeleted)
		{
			return false;
		}
		if (selectedObject.InstanceId == gdp.GetCurrentCharacterId().GetValueOrDefault())
		{
			return false;
		}
		// Friendly NPCs (for example Vasiliy Ivanych) publish Combat_IsPotentialPlayerFriend = 1.
		if (ReadPropertyBool(selectedObject.GetProperty(268448000u)) == true)
		{
			return false;
		}
		// Hidden enemies (Slavering Mist Wolf in the mist) publish Condition_Hidden = 1.
		if (IsHiddenCondition(selectedObject))
		{
			return false;
		}
		// Breakables and quest objects are never rotation targets, even when
		// they publish an attackable flag.
		if (IsNonCombatObjectType(selectedObject))
		{
			return false;
		}
		if (ReadPropertyBool(selectedObject.GetProperty(268437503u)) == true)
		{
			return true;
		}
		IProperty property2 = selectedObject.GetProperty(268435581u);
		if (property2?.Value != null)
		{
			try
			{
				if (Convert.ToInt32(property2.Value) > 0)
				{
					return true;
				}
				return false;
			}
			catch
			{
			}
		}
		uint? num = selectedObject.WeeniePropertyCollection?.GetEnumProperty(287u)?.UInt32Value;
		if (num.HasValue)
		{
			switch ((WeenieType)num.Value)
			{
			case WeenieType.Trap:
			case WeenieType.Chest:
			case WeenieType.Door:
			case WeenieType.Collectable:
				return false;
			}
		}
		if (num.HasValue && !((num.Value & (uint)MajorWeenieType.MajorTypeMask) == ((uint)MajorWeenieType.Monster & (uint)MajorWeenieType.MajorTypeMask) && (num.Value & 0x10000u) != 0u))
		{
			return false;
		}
		if (!selectedObject.HitPoints_Max.HasValue || selectedObject.HitPoints_Max.Value <= 0)
		{
			return false;
		}
		IReadOnlyList<IPartyMember> readOnlyList = (gdp as IDdoGameDataProvider)?.GetPartyMembers();
		if (readOnlyList != null && !string.IsNullOrEmpty(selectedObject.Name))
		{
			foreach (IPartyMember item in readOnlyList)
			{
				if (item.IsValid() && item.Connected() && string.Equals(item.Name, selectedObject.Name, StringComparison.OrdinalIgnoreCase))
				{
					return false;
				}
			}
		}
		return true;
	}


	internal void EnrichFromApi(RotationAbility ability)
	{
		if (!ability.ReferenceDid.HasValue || ability.ReferenceDid.Value == 0)
		{
			return;
		}
		uint value = ability.ReferenceDid.Value;
		lock (_enrichLock)
		{
			if (_enrichedDid.Contains(value))
			{
				return;
			}
		}
		try
		{
			IPropertyMaster propertyMaster = _gameDataProvider?.PropertyMaster;
			if (propertyMaster == null)
			{
				return;
			}
			IPropertyCollection propertyCollection = propertyMaster.GetPropertyCollection(value);
			if (propertyCollection == null)
			{
				return;
			}
			double? num = null;
			IProperty property = propertyCollection.GetProperty(268443083u);
			if (property is IFloatProperty { FloatValue: var floatValue } floatProperty && floatValue.GetValueOrDefault() > 0f)
			{
				num = floatProperty.FloatValue;
			}
			IProperty property2 = propertyCollection.GetProperty(268443084u);
			if (property2 is IFloatProperty { FloatValue: var floatValue2 } floatProperty2 && floatValue2.GetValueOrDefault() > 0f && (!num.HasValue || (double?)floatProperty2.FloatValue > num.Value))
			{
				num = floatProperty2.FloatValue;
			}
			IProperty property3 = propertyCollection.GetProperty(268443085u);
			if (property3 is IFloatProperty { FloatValue: var floatValue3 } floatProperty3 && floatValue3.GetValueOrDefault() > 0f && (!num.HasValue || (double?)floatProperty3.FloatValue > num.Value))
			{
				num = floatProperty3.FloatValue;
			}
			if (num.HasValue && num.Value > 0.0 && ability.CooldownMs <= 0)
			{
				ability.CooldownMs = (long)(num.Value * 1000.0);
				Log($"SDK: set cooldown [{ability.Name}] = {num.Value}s");
			}
			lock (_enrichLock)
			{
				_enrichedDid.Add(value);
			}
		}
		catch (Exception ex)
		{
			Log($"SDK enrichment error for [{ability.Name}] (0x{value:X8}): {ex.Message}");
		}
	}


	internal void DiscoverToggleProperty(RotationAbility ability)
	{
		if (string.IsNullOrEmpty(ability.Name))
		{
			return;
		}
		string key = ability.Name.Trim().ToLowerInvariant();
		if (ToggleStatePropertyMap.TryGetValue(key, out (uint, string) value))
		{
			(ability.ToggleStatePropertyDid, ability.ToggleExpectedValue) = value;
			Log($"Toggle prop: [{ability.Name}] = 0x{value.Item1:X8} (static map)");
		}
		else
		{
			if (ability.ToggleStatePropertyDid != 0)
			{
				return;
			}
			try
			{
				uint valueOrDefault = ability.ReferenceDid.GetValueOrDefault();
				if (valueOrDefault == 0)
				{
					return;
				}
				IPropertyMaster propertyMaster = _gameDataProvider?.PropertyMaster;
				if (propertyMaster == null)
				{
					return;
				}
				IPropertyCollection propertyCollection = propertyMaster.GetPropertyCollection(valueOrDefault);
				if (propertyCollection != null)
				{
					IProperty property = propertyCollection.GetProperty(268442951u);
					if (property is IUInt32Property { UInt32Value: { } uInt32Value } && uInt32Value != 0)
					{
						ability.ToggleStatePropertyDid = uInt32Value;
						ability.ToggleExpectedValue = "1";
						Log($"Toggle prop: [{ability.Name}] = 0x{uInt32Value:X8} (auto-discovered)");
					}
				}
			}
			catch
			{
			}
		}
	}

	internal void ClearToggleCache()
	{
		_sessionToggleFired.Clear();
		_cachedAttackSlot = null;
		_cachedAttackSlotIndex = -1;
		_autoAttackWasFiredThisZone = false;
		foreach (RotationAbility toggleBuff in ToggleBuffs)
		{
			toggleBuff.CachedHotbarIndex = -1;
		}
	}

	internal void ReloadToggleBuffStatesFromConfig()
	{
		if (_config?.ReloadToggleStates == null || _config.ReloadToggleStates.Count == 0)
			return;
		bool changed = false;
		foreach (var kvp in _config.ReloadToggleStates)
		{
			if (!kvp.Value)
				continue;
			string name = kvp.Key;
			if (ToggleBuffs.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)))
				continue;
			RotationAbility ab = new RotationAbility
			{
				Name = name,
				KeyLabel = name,
				Autocast = true
			};
			DetectToggleReferenceDid(ab);
			if (ab.ReferenceDid.HasValue && ab.ReferenceDid.Value != 0)
			{
				ToggleBuffs.Add(ab);
				Log($"Toggle auto-migration: added [{name}] from ReloadToggleStates — DID=0x{ab.ReferenceDid.Value:X8}");
				changed = true;
			}
			else
			{
				Log($"Toggle auto-migration: [{name}] had no ReferenceDid (not on hotbar), skipping");
			}
		}
		if (changed)
			SaveToggleBuffs();
	}

	internal void DetectToggleReferenceDid(RotationAbility ability)
	{
		if (string.IsNullOrEmpty(ability.Name) || (ability.ReferenceDid.HasValue && ability.ReferenceDid != 0))
		{
			return;
		}
		try
		{
			IHotbarSlot[] array = _gameDataProvider?.GetHotbarMap();
			if (array == null)
			{
				return;
			}
			string text = ability.Name.Trim().ToLowerInvariant();
			IHotbarSlot[] array2 = array;
			foreach (IHotbarSlot hotbarSlot in array2)
			{
				if (hotbarSlot == null || hotbarSlot.ReferenceDid == 0)
				{
					continue;
				}
				IPropertyMaster propertyMaster = _gameDataProvider?.PropertyMaster;
				if (propertyMaster == null)
				{
					continue;
				}
				IPropertyCollection propertyCollection = propertyMaster.GetPropertyCollection(hotbarSlot.ReferenceDid);
				if (propertyCollection == null)
				{
					continue;
				}
				IStringProperty stringProperty = propertyCollection.GetStringProperty(1u);
				if (stringProperty != null && !string.IsNullOrEmpty(stringProperty.StringValue))
				{
					string text2 = stringProperty.StringValue.Trim().ToLowerInvariant();
					if (text2 == text)
					{
						ability.ReferenceDid = hotbarSlot.ReferenceDid;
						ability.InvokeBar = hotbarSlot.Bar;
						ability.InvokeSlot = hotbarSlot.Slot;
						Log($"Toggle slot: [{ability.Name}] found at Bar{hotbarSlot.Bar + 1} Slot{hotbarSlot.Slot + 1} — ReferenceDid=0x{hotbarSlot.ReferenceDid:X8}");
						return;
					}
				}
			}
			Log("Toggle slot: [" + ability.Name + "] not found on hotbar");
			try
			{
				SearchResult match = GameCache.SearchBestMatchAsync(ability.Name).GetAwaiter().GetResult();
				if (match != null && match.Id > 0)
				{
					ability.ReferenceDid = (uint)match.Id;
					ability.InvokeBar = null;
					ability.InvokeSlot = null;
					Log($"Toggle slot: [{ability.Name}] found via DatAPI — DID=0x{match.Id:X8}");
				}
			}
			catch { }
		}
		catch (Exception ex)
		{
			Log("DetectToggleReferenceDid error: " + ex.Message);
		}
	}


	internal void DiscoverTogglePropertyForAll()
	{
		foreach (RotationAbility toggleBuff in ToggleBuffs)
		{
			DiscoverToggleProperty(toggleBuff);
		}
		SaveToggleBuffs();
	}

	internal void EnrichHotbarFromApi(HotbarAbility hotbar)
	{
		if (hotbar.ReferenceDid == 0)
		{
			return;
		}
		uint referenceDid = hotbar.ReferenceDid;
		lock (_enrichLock)
		{
			if (_enrichedDid.Contains(referenceDid))
			{
				return;
			}
		}
		try
		{
			IPropertyMaster propertyMaster = _gameDataProvider?.PropertyMaster;
			if (propertyMaster == null)
			{
				return;
			}
			IPropertyCollection propertyCollection = propertyMaster.GetPropertyCollection(referenceDid);
			if (propertyCollection == null)
			{
				return;
			}
			double? num = null;
			IProperty property = propertyCollection.GetProperty(268443083u);
			if (property is IFloatProperty { FloatValue: var floatValue } floatProperty && floatValue.GetValueOrDefault() > 0f)
			{
				num = floatProperty.FloatValue;
			}
			IProperty property2 = propertyCollection.GetProperty(268443084u);
			if (property2 is IFloatProperty { FloatValue: var floatValue2 } floatProperty2 && floatValue2.GetValueOrDefault() > 0f && (!num.HasValue || (double?)floatProperty2.FloatValue > num.Value))
			{
				num = floatProperty2.FloatValue;
			}
			IProperty property3 = propertyCollection.GetProperty(268443085u);
			if (property3 is IFloatProperty { FloatValue: var floatValue3 } floatProperty3 && floatValue3.GetValueOrDefault() > 0f && (!num.HasValue || (double?)floatProperty3.FloatValue > num.Value))
			{
				num = floatProperty3.FloatValue;
			}
			if (num.HasValue && num.Value > 0.0 && hotbar.CooldownMs <= 0)
			{
				hotbar.CooldownMs = (long)(num.Value * 1000.0);
			}
			IProperty property4 = propertyCollection.GetProperty(268442188u);
			if (property4 is IBitFieldProperty bitFieldProperty)
			{
				bool flag = bitFieldProperty.Values?.Contains<string>("Foe", StringComparer.OrdinalIgnoreCase) ?? false;
				bool flag2 = bitFieldProperty.Values?.Contains<string>("Self", StringComparer.OrdinalIgnoreCase) ?? false;
				if (flag && flag2)
				{
					hotbar.ApiTargetType = "Foe,Self";
				}
				else if (flag)
				{
					hotbar.ApiTargetType = "Foe";
				}
				else if (flag2)
				{
					hotbar.ApiTargetType = "Self";
				}
				else
				{
					hotbar.ApiTargetType = "";
				}
			}
			IProperty property5 = propertyCollection.GetProperty(268438089u);
			if (property5 is IByteProperty byteProperty)
			{
				hotbar.ApiIsHarmful = byteProperty.ByteValue != 0;
			}
			lock (_enrichLock)
			{
				_enrichedDid.Add(referenceDid);
			}
		}
		catch (Exception ex)
		{
			Log($"SDK enrichment error for [{hotbar.Name}] (0x{referenceDid:X8}): {ex.Message}");
		}
	}

	internal bool AnyTriggerDown()
	{
		return IsKeyDown(_config.TriggerKey) || IsKeyDown(_config.TriggerKey2);
	}

	/* DH5-PORT: GetPluginUI() removed (no IPluginUI in DH5) */

	public void Terminate()
	{
		Shutdown();
	}

	public void Initialize(IDdoGameDataProvider gameDataProvider, IDdoEventProvider eventProvider, string folder)
	{
		_gameDataProvider = gameDataProvider;
		_eventProvider = eventProvider;
		_pluginFolder = folder;
		if (!Directory.Exists(AppDataDir))
		{
			Directory.CreateDirectory(AppDataDir);
		}
		RotationConfig.RotationConfigLog = Log;
		_config = RotationConfig.Load(Path.Combine(folder, "RotationHelper.json"));
		SwapToCharacterConfig();
		LoadRotation();
		LoadNukeRotation();
		LoadBuffOrder();
		LoadEmergency();
		LoadToggleBuffs();
		ReloadToggleBuffStatesFromConfig();
		BuffManager = new BuffManager(_gameDataProvider, _eventProvider, _pluginFolder, BuffLog, GameCache);
		BuffManager.Initialize();
		BuffManager.OnEffectDidCaptured = RememberBuffEffectDid;
		BuffManager.DisableInPublicAreas = _config.BuffDisablePublic;
		BuffManager.EnabledZoneDids = _config.EnabledZoneDids;
		try
		{
			_eventProvider.Party.OnMemberLeft.AddHandler(delegate(ulong memberId, string memberName)
			{
				lock (_lock)
				{
					ClearPartyBuffTimesForMember(memberId);
					_seenPartyMembers.TryRemove(memberId, out var _);
					if (_pendingBuffTargetId == memberId)
					{
						_pendingBuffTargetId = null;
						_pendingBuffAbility = null;
						_pendingBuffRevertId = null;
					}
				}
				BuffLog($"PARTY MEMBER LEFT [{memberName}] id={memberId} — cleared buff timers");
				return Task.CompletedTask;
			});
		}
		catch (Exception ex)
		{
			Log("OnMemberLeft subscribe failed: " + ex.Message);
		}
		_pollTimer = new System.Threading.Timer(delegate
		{
			PollTrigger();
		}, null, 0, 50);
		_autocastTimer = new System.Threading.Timer(delegate
		{
			Task.Run(() => AutocastTick());
		}, null, 1000, 20);
		_refreshTimer = new System.Threading.Timer(delegate
		{
			Task.Run(() => RefreshAbilityCommands());
		}, null, 3000, 5000);
		_eventProvider.OnHotbarUsage.AddHandler(delegate(IHotbarSlot slot)
		{
			_lastHotbarUsageTime = DateTime.UtcNow;
			if (slot != null && slot.ReferenceDid != 0)
			{
				Log($"HOTBAR: DID=0x{slot.ReferenceDid:X8} Bar{slot.Bar + 1} Slot{slot.Slot + 1}");
				uint referenceDid = slot.ReferenceDid;
				lock (_lock)
				{
					foreach (RotationAbility item in Rotation.Concat(NukeRotation))
					{
						if (item.ReferenceDid.GetValueOrDefault() == referenceDid)
						{
							item.LastFired = DateTime.UtcNow;
							item.LastConfirmedCastUtc = DateTime.UtcNow;
							item.UsesThisRest++;
							break;
						}
					}
					foreach (RotationAbility toggleBuff in ToggleBuffs)
					{
						if (toggleBuff.ReferenceDid.GetValueOrDefault() == referenceDid)
						{
							toggleBuff.LastFired = DateTime.UtcNow;
							toggleBuff.UsesThisRest++;
							break;
						}
					}
					foreach (RotationAbility item2 in BuffOrder)
					{
						if (item2.ReferenceDid.GetValueOrDefault() == referenceDid)
						{
							item2.LastFired = DateTime.UtcNow;
							item2.UsesThisRest++;
							break;
						}
					}
					foreach (RotationAbility item3 in Emergency)
					{
						if (item3.ReferenceDid.GetValueOrDefault() == referenceDid)
						{
							item3.LastFired = DateTime.UtcNow;
							item3.UsesThisRest++;
							break;
						}
					}
					if (referenceDid == 1879062547)
					{
						_sessionToggleFired.Remove(referenceDid);
						_lastManualAutoAttackToggle = DateTime.UtcNow;
					}
				}
				return Task.CompletedTask;
			}
			return Task.CompletedTask;
		});
		// The game confirms every hotbar activation it actually accepts. Recording
		// that gives the rotation a true "a cast just happened" signal, so presses
		// can be spaced from real confirmations instead of estimated cooldowns.
		_eventProvider.OnHotbarUsage.AddHandler(delegate(IHotbarSlot usedSlot)
		{
			try
			{
				if (usedSlot != null)
				{
					lock (_lock)
					{
						_lastHotbarUsageUtc = DateTime.UtcNow;
						foreach (RotationAbility confirmed in Rotation.Concat(NukeRotation))
						{
							if (confirmed.InvokeBar.HasValue && confirmed.InvokeSlot.HasValue && confirmed.InvokeBar.Value == usedSlot.Bar && confirmed.InvokeSlot.Value == usedSlot.Slot)
							{
								confirmed.LastFired = DateTime.UtcNow;
								confirmed.LastConfirmedCastUtc = DateTime.UtcNow;
								break;
							}
						}
					}
				}
			}
			catch
			{
			}
			return Task.CompletedTask;
		});
		_eventProvider.OnMapAreaChange.AddHandler(delegate(uint newAreaDid)
		{
			lock (_lock)
			{
				// DH raises this event over and over for the same area (dozens of
				// times a second in some zones). Every raise used to zero each
				// ability's LastFired, so the whole rotation looked brand new at
				// once and the plugin machine-gunned the hotbar. That spam ate the
				// game's global recast, which is what made abilities feel like they
				// were sitting unused. Only a genuinely different area counts as a
				// zone change, and even then the per-ability cooldowns stay put.
				if (newAreaDid == _lastAreaDid)
				{
					return Task.CompletedTask;
				}
				_lastAreaDid = newAreaDid;
				_lastMapChangeTime = DateTime.UtcNow;
				ResetUsesThisRest();
				Log($"ZONE CHANGE detected (area 0x{newAreaDid:X8}) - resetting zone state");
				_knownZoneDids.Add(newAreaDid);
				ClearToggleCache();
				_pendingEmergencyTargetId = null;
				_pendingEmergencyAbility = null;
				_pendingTargetRevertId = null;
				_pendingBuffTargetId = null;
				_pendingBuffAbility = null;
				_pendingBuffRevertId = null;
				// Sub-area changes inside the same quest keep the timers. A new
				// quest instance (or a failed lookup) clears them, so a stale
				// timer never blocks a party buff in a new zone.
				try
				{
					ulong questDid = _gameDataProvider?.GetInstanceQuestDidAsync().GetAwaiter().GetResult() ?? 0UL;
					if (!_partyBuffQuestInit || questDid != _lastPartyBuffQuestDid)
					{
						ClearPartyBuffTimes();
						_lastPartyBuffQuestDid = questDid;
						_partyBuffQuestInit = true;
					}
				}
				catch
				{
					ClearPartyBuffTimes();
				}
				BuffManager?.ResetZoneState();
			}
			return Task.CompletedTask;
		});
		_eventProvider.OnProgressStart.AddHandler(delegate
		{
			_progressActive = true;
			Log("Progress start (shrine/recall/etc) — pausing autocast");
			return Task.CompletedTask;
		});
		_eventProvider.OnProgressStop.AddHandler(delegate
		{
			_progressActive = false;
			ResetUsesThisRest();
			Log("Progress stop — resuming autocast");
			return Task.CompletedTask;
		});
		try
		{
			_eventProvider.OnEnterPortalSpace.AddHandler(delegate
			{
				_inPortalSpace = true;
				Log("Portal space enter — pausing");
				return Task.CompletedTask;
			});
			_eventProvider.OnExitPortalSpace.AddHandler(delegate
			{
				_inPortalSpace = false;
				ResetUsesThisRest();
				Log("Portal space exit — resuming");
				return Task.CompletedTask;
			});
		}
		catch (Exception ex) { Log("Portal space subscribe failed: " + ex.Message); }
		try
		{
			_eventProvider.OnHotbarChange.AddHandler(delegate(HotbarChangeArgs change)
			{
				_cachedAttackSlot = null;
				_cachedAttackSlotIndex = -1;
				lock (_lock)
				{
					foreach (RotationAbility a in Rotation.Concat(NukeRotation).Concat(BuffOrder).Concat(Emergency).Concat(ToggleBuffs))
					{
						if (a != null)
						{
							a.CachedHotbarIndex = -1;
						}
					}
				}
				if (change != null)
				{
					Log($"HOTBAR CHANGE bar={change.Bar + 1} slot={change.Slot + 1} — cache cleared");
				}
				return Task.CompletedTask;
			});
		}
		catch (Exception ex) { Log("OnHotbarChange subscribe failed: " + ex.Message); }
		try
		{
			_eventProvider.OnResurrectAttempt.AddHandler(delegate
			{
				_pendingPressAbility = null;
				_pendingPressUtc = DateTime.MinValue;
				Log("Resurrect attempt — press state cleared");
				return Task.CompletedTask;
			});
			_eventProvider.OnLevelup.AddHandler(delegate
			{
				EnrichClear();
				Log("Level up — ability enrichment cache cleared");
				return Task.CompletedTask;
			});
			_eventProvider.OnEnhancementTreeUpdated.AddHandler(delegate(uint treeDid)
			{
				EnrichClear();
				Log($"Enhancement tree 0x{treeDid:X8} updated — cache cleared");
				return Task.CompletedTask;
			});
			_eventProvider.OnDestinyTreeUpdated.AddHandler(delegate(uint treeDid)
			{
				EnrichClear();
				Log($"Destiny tree 0x{treeDid:X8} updated — cache cleared");
				return Task.CompletedTask;
			});
			_eventProvider.OnReaperTreeUpdated.AddHandler(delegate(uint treeDid)
			{
				EnrichClear();
				Log($"Reaper tree 0x{treeDid:X8} updated — cache cleared");
				return Task.CompletedTask;
			});
		}
		catch (Exception ex) { Log("Player event subscribe failed: " + ex.Message); }
		_eventProvider.OnLogin.AddHandler(delegate
		{
			SwapToCharacterConfig();
			return Task.CompletedTask;
		});
		SwapToCharacterConfig();
		try
		{
			_eventProvider.OnAddAlert.AddHandler(delegate(IAddAlert alert)
			{
				HandleGameAlert(alert);
				return Task.CompletedTask;
			});
		}
		catch (Exception ex) { Log("OnAddAlert subscribe failed: " + ex.Message); }
	}


	private void Shutdown()
	{
		StopRotation();
		StopBuffRotation();
		_pollTimer?.Dispose();
		_autocastTimer?.Dispose();
		_refreshTimer?.Dispose();
		BuffManager?.Shutdown();
		SaveConfig();
		SaveRotation();
		SaveNukeRotation();
		SaveBuffOrder();
		SaveToggleBuffs();
		SaveEmergency();
		try { GameCache?.Dispose(); } catch { }
	}

	private int _pollBusy;

	private void PollTrigger()
	{
		if (System.Threading.Interlocked.Exchange(ref _pollBusy, 1) != 0)
		{
			return;
		}
		try
		{
			if (_config == null)
			{
				return;
			}
			if (_config.PauseToggleKey != 0)
			{
				bool flag = (NativeMethods.GetAsyncKeyState(_config.PauseToggleKey) & 0x8000) != 0;
				if (flag && !_pauseWasHeld)
				{
					_pauseWasHeld = true;
					_paused = !_paused;
					Log($"PAUSE {(_paused ? "ON" : "OFF")} (key 0x{_config.PauseToggleKey:X2})");
					if (_paused)
					{
						StopRotation();
						StopBuffRotation();
					}
				}
				else if (!flag && _pauseWasHeld)
				{
					_pauseWasHeld = false;
				}
			}
			if (_paused)
			{
				return;
			}
			if (_config.TriggerKey != 0 || _config.TriggerKey2 != 0)
			{
				bool flag2 = AnyTriggerDown();
				if (flag2 && !_triggerWasHeld)
				{
					_triggerWasHeld = true;
					Log($"Trigger DOWN (0x{_config.TriggerKey:X2})");
					Task.Run(delegate
					{
						RunRotation();
					});
				}
				else if (!flag2 && _triggerWasHeld)
				{
					_triggerWasHeld = false;
					Log($"Trigger UP (0x{_config.TriggerKey:X2})");
				}
			}
			if (_config.BuffTriggerKey == 0 || _config.BuffTriggerKey == _config.TriggerKey)
			{
				return;
			}
			bool flag3 = IsKeyDown(_config.BuffTriggerKey);
			if (flag3 && !_buffTriggerWasHeld)
			{
				_buffTriggerWasHeld = true;
				Log($"Buff Trigger DOWN (0x{_config.BuffTriggerKey:X2})");
				Task.Run(delegate
				{
					RunBuffRotation();
				});
			}
			else if (!flag3 && _buffTriggerWasHeld)
			{
				_buffTriggerWasHeld = false;
				Log($"Buff Trigger UP (0x{_config.BuffTriggerKey:X2})");
			}
		}
		catch (Exception ex)
		{
			Log("PollTrigger error: " + ex.Message);
		}
		finally
		{
			System.Threading.Interlocked.Exchange(ref _pollBusy, 0);
		}
	}

	private void RunRotation()
	{
		lock (_lock)
		{
			if (_isRunning)
			{
				return;
			}
			_isRunning = true;
			_rotationCts = new CancellationTokenSource();
		}
		CancellationToken token = _rotationCts.Token;
		try
		{
			Log("=== ROTATION START ===");
			_rotationIndex = 0;
			while (!token.IsCancellationRequested)
			{
				if (!AnyTriggerDown())
				{
					Log("ROTATION: trigger released, exiting");
					break;
				}
				// Breakables (boxes) and quest items (crests, collectables) must
				// not start the rotation, even when the trigger is held on them.
				if (_gameDataProvider != null && _selectedObject != null && !IsHostileOrBreakable(_gameDataProvider))
				{
					if ((DateTime.UtcNow - _lastNonCombatHoldLogTime).TotalSeconds >= 2.0)
					{
						_lastNonCombatHoldLogTime = DateTime.UtcNow;
						uint? heldWt = _selectedObject.WeeniePropertyCollection?.GetEnumProperty(287u)?.UInt32Value;
						Log($"ROTATION HELD [{_selectedObject.Name ?? "?"}] is not an enemy (weenie=0x{heldWt.GetValueOrDefault():X})");
					}
					_rotationIndex = 0;
					Task.Delay(100, token).Wait(token);
					continue;
				}
				DateTime utcNow = DateTime.UtcNow;
				if ((utcNow - _lastFireTime).TotalMilliseconds < (double)_config.MinFireIntervalMs)
				{
					Task.Delay(50, token).Wait(token);
					continue;
				}
				List<RotationAbility> list;
				lock (_lock)
				{
					list = ActiveRotation.ToList();
				}
				if (list.Count == 0)
				{
					Log("ROTATION: snapshot empty, waiting");
					Task.Delay(100, token).Wait(token);
					continue;
				}
				Log($"ROTATION iteration: {list.Count} abilities");
				bool flag = false;
				long num = long.MaxValue;
				if (_config.SmartOrder)
				{
					List<RotationAbility> list2 = new List<RotationAbility>();
					for (int i = 0; i < list.Count; i++)
					{
						RotationAbility rotationAbility = list[i];
						if (IsOnCooldown(rotationAbility))
						{
							long remainingCooldownMs = GetRemainingCooldownMs(rotationAbility);
							if (remainingCooldownMs > 0 && remainingCooldownMs < num)
							{
								num = remainingCooldownMs;
							}
						}
						else if (!rotationAbility.ReferenceDid.HasValue || rotationAbility.ReferenceDid == 0 || (utcNow - rotationAbility.LastFired).TotalMilliseconds < 150.0)
						{
							continue;
						}
						else if (!MeetsConditions(rotationAbility))
						{
							Log($"ROTATION condition fail [{i}] {rotationAbility.Name}");
						}
						else
						{
							list2.Add(rotationAbility);
						}
					}
					RotationAbility rotationAbility2 = PickBestAbility(list2);
					if (rotationAbility2 != null && FireAbility(rotationAbility2, skipCooldown: true))
					{
						Log("ROTATION fire (smart) " + rotationAbility2.Name);
						rotationAbility2.LastFired = DateTime.UtcNow;
						flag = true;
						_lastFireTime = DateTime.UtcNow;
						int num2 = Math.Max(50, _config.PressDelayMs);
						for (int j = 0; j < num2; j += 20)
						{
							if (token.IsCancellationRequested)
							{
								break;
							}
							if (!AnyTriggerDown())
							{
								break;
							}
							Task.Delay(20, token).Wait(token);
						}
					}
				}
			else
				{
					int startIdx = _rotationIndex % list.Count;
					for (int kk = 0; kk < list.Count; kk++)
					{
						int k = (startIdx + kk) % list.Count;
						RotationAbility rotationAbility3 = list[k];
						Log($"ROTATION check index={k}/{list.Count} name={rotationAbility3.Name}");
						if (!IsOnCooldownForAutocast(rotationAbility3))
						{
							if (!rotationAbility3.ReferenceDid.HasValue || rotationAbility3.ReferenceDid == 0 || (utcNow - rotationAbility3.LastFired).TotalMilliseconds < 150.0)
							{
								continue;
							}
							if (!MeetsConditions(rotationAbility3))
							{
								Log($"ROTATION condition fail [{k}] {rotationAbility3.Name}");
							}
							else
							{
								if (!FireAbility(rotationAbility3, skipCooldown: true))
								{
									continue;
								}
								Log($"ROTATION fire index={k} name={rotationAbility3.Name}");
								rotationAbility3.LastFired = DateTime.UtcNow;
								_lastRotationFireUtc = DateTime.UtcNow;
								flag = true;
								_lastFireTime = DateTime.UtcNow;
								_rotationIndex = (k + 1) % list.Count;
								int num3 = Math.Max(50, _config.PressDelayMs);
								for (int l = 0; l < num3; l += 20)
								{
									if (token.IsCancellationRequested)
									{
										break;
									}
								if (!AnyTriggerDown())
								{
									break;
								}
									Task.Delay(20, token).Wait(token);
								}
								break;
							}
						}
						else
						{
							long remainingCooldownMs2 = GetRemainingCooldownMs(rotationAbility3);
							if (remainingCooldownMs2 > 0 && remainingCooldownMs2 < num)
							{
								num = remainingCooldownMs2;
							}
						}
					}
				}
				if (!flag)
				{
					long num4 = ((num < long.MaxValue) ? Math.Clamp(num + 200, 100L, 10000L) : 500);
					Log($"ROTATION: nothing fired, waiting {num4}ms for cooldowns");
					Task.Delay((int)num4, token).Wait(token);
				}
			}
		}
		catch (OperationCanceledException)
		{
		}
		catch (AggregateException)
		{
		}
		catch (Exception ex3)
		{
			Log("Rotation error: " + ex3.Message);
		}
		finally
		{
			_isRunning = false;
		}
	}

	private void RunBuffRotation()
	{
		lock (_lock)
		{
			if (_buffIsRunning)
			{
				return;
			}
			_buffIsRunning = true;
			_buffCts = new CancellationTokenSource();
		}
		CancellationToken token = _buffCts.Token;
		try
		{
			while (!token.IsCancellationRequested)
			{
				if (!IsKeyDown(_config.BuffTriggerKey))
				{
					Log("BUFF: trigger released, exiting");
					break;
				}
				DateTime utcNow = DateTime.UtcNow;
				if ((utcNow - _lastFireTime).TotalMilliseconds < (double)_config.MinFireIntervalMs)
				{
					Task.Delay(50, token).Wait(token);
					continue;
				}
				List<RotationAbility> list;
				lock (_lock)
				{
					list = BuffOrder.ToList();
				}
				if (list.Count == 0)
				{
					Log("BUFF: snapshot empty, waiting");
					Task.Delay(100, token).Wait(token);
					continue;
				}
				Log($"BUFF iteration: {list.Count} abilities");
				bool flag = false;
				long num = long.MaxValue;
				for (int i = 0; i < list.Count; i++)
				{
					RotationAbility rotationAbility = list[i];
					Log($"BUFF check index={i}/{list.Count} name={rotationAbility.Name} cmd={rotationAbility.CommandValue} cd={rotationAbility.CooldownMs}ms");
					// Only buffs with Active on may fire. BuffOnMissing only picks the
					// mode (automatic or manual timer); it does not enable a buff.
					if (!rotationAbility.Autocast || !rotationAbility.ReferenceDid.HasValue || rotationAbility.ReferenceDid == 0)
					{
						continue;
					}
					if (!IsOnCooldown(rotationAbility))
					{
						if (!FireAbility(rotationAbility, skipCooldown: true))
						{
							continue;
						}
						Log($"BUFF fire index={i} name={rotationAbility.Name}");
						flag = true;
						_lastFireTime = DateTime.UtcNow;
						int num2 = Math.Max(50, _config.BuffPressDelayMs);
						for (int j = 0; j < num2; j += 20)
						{
							if (token.IsCancellationRequested)
							{
								break;
							}
							if (!IsKeyDown(_config.BuffTriggerKey))
							{
								StopBuffRotation();
								return;
							}
							Task.Delay(20, token).Wait(token);
						}
						break;
					}
					long remainingCooldownMs = GetRemainingCooldownMs(rotationAbility);
					if (remainingCooldownMs > 0 && remainingCooldownMs < num)
					{
						num = remainingCooldownMs;
					}
					Log($"BUFF skip index={i} - on cooldown (remaining={remainingCooldownMs}ms)");
				}
				if (!flag)
				{
					long num3 = ((num < long.MaxValue) ? Math.Clamp(num + 200, 100L, 10000L) : 500);
					Log($"BUFF: nothing fired, waiting {num3}ms for cooldowns");
					Task.Delay((int)num3, token).Wait(token);
				}
			}
		}
		catch (OperationCanceledException)
		{
		}
		catch (AggregateException)
		{
		}
		catch (Exception ex3)
		{
			Log("Buff rotation error: " + ex3.Message);
		}
		finally
		{
			_buffIsRunning = false;
		}
	}

	internal void StopBuffRotation()
	{
		lock (_lock)
		{
			_buffCts?.Cancel();
			_buffIsRunning = false;
		}
	}

	internal void StopRotation()
	{
		lock (_lock)
		{
			_rotationCts?.Cancel();
			_isRunning = false;
		}
		try
		{
			if (_gameDataProvider != null && _gameDataProvider.IsHeldAttack())
			{
				_gameDataProvider.StopHeldAttack();
				Log("StopRotation: StopHeldAttack");
			}
		}
		catch (Exception ex)
		{
			Log("StopRotation: StopHeldAttack failed: " + ex.Message);
		}
	}

	private bool IsOnCooldown(RotationAbility ability)
	{
		if (ability.ReferenceDid.GetValueOrDefault() == 0)
		{
			return false;
		}
		if (ability.CooldownTimerDid1 == 0 && ability.CooldownTimerDid2 == 0 && ability.CooldownTimerDid3 == 0)
		{
			RefreshAbilityTimerDids(ability);
		}
		if ((ability.CooldownTimerDid1 != 0 || ability.CooldownTimerDid2 != 0 || ability.CooldownTimerDid3 != 0) && GetEntityCooldownMs(ability) > 0)
		{
			return true;
		}
		return GetManualCooldownRemainingMs(ability) > 0L;
	}

	private static long GetManualCooldownRemainingMs(RotationAbility ability)
	{
		if (ability == null || ability.CooldownMs <= 0L || ability.LastFired == default(DateTime))
		{
			return 0L;
		}
		double remaining = (double)ability.CooldownMs - (DateTime.UtcNow - ability.LastFired).TotalMilliseconds;
		return (remaining > 0.0) ? (long)remaining : 0L;
	}

	// Autocast should fire the instant an ability is usable again in game. The
	// stored CooldownMs value is an estimate used for display and manual timing
	// only; gating autocast on it made abilities sit idle for several seconds
	// after they were already available. So for autocast we trust the game's own
	// cooldown timer plus a small spacing floor, which stops a single ability
	// from machine-gunning its hotbar slot and cancelling whatever queued behind
	// it.
	// Returns true only while the in-game clock is really ticking. If it is
	// frozen the cooldown timers cannot be interpreted, so callers have to fall
	// back to the CD(s) value instead. Sampled at most every 100 ms so the
	// per-tick per-ability checks stay cheap.
	private bool GameClockIsAdvancing()
	{
		if ((DateTime.UtcNow - _lastClockSampleUtc).TotalMilliseconds < 100.0)
		{
			return _lastClockSampleTrusted;
		}
		_lastClockSampleUtc = DateTime.UtcNow;
		bool trusted = _gameClockTrusted && (DateTime.UtcNow - _lastClockAdvanceUtc).TotalSeconds <= 5.0;
		try
		{
			IEntity currentCharacter = _currentEntity;
			IProperty property = currentCharacter?.GetProperty(GameTimeDid);
			if (property?.Value != null)
			{
				double now = Convert.ToDouble(property.Value);
				if (now > 0.0)
				{
					if (!double.IsNaN(_lastObservedGameTime) && now - _lastObservedGameTime > 0.001)
					{
						_gameClockTrusted = true;
						_lastClockAdvanceUtc = DateTime.UtcNow;
					}
					if (double.IsNaN(_lastObservedGameTime) || now > _lastObservedGameTime)
					{
						_lastObservedGameTime = now;
					}
					trusted = _gameClockTrusted && (DateTime.UtcNow - _lastClockAdvanceUtc).TotalSeconds <= 5.0;
				}
			}
		}
		catch
		{
		}
		_lastClockSampleTrusted = trusted;
		return trusted;
	}

	// Reads the ability's own timer property to see whether the game currently
	// considers it to be recovering. Each ability carries its own timer property
	// id (CooldownTimerDid2). While the ability is cooling that property holds a
	// non-zero value; once the ability can be used again it reads zero. That
	// needs no clock at all, which matters because the game clock cannot be read.
	//
	// Some timer properties are absolute timestamps that are never zero. In that
	// case SeenZero never becomes true and the ability is never treated as
	// cooling, so behaviour is exactly what it was before this check existed.
	private bool TryReadAbilityRemaining(RotationAbility ability, out double remainingSeconds)
	{
		remainingSeconds = 0.0;
		if (ability == null)
		{
			return false;
		}
		uint did = ability.CooldownTimerDid2;
		if (did == 0u || did == GameTimeDid)
		{
			return false;
		}
		IEntity current = _currentEntity;
		if (current == null)
		{
			return false;
		}
		double raw;
		try
		{
			IProperty property = current.GetProperty(did);
			if (property?.Value == null)
			{
				return false;
			}
			raw = Convert.ToDouble(property.Value);
		}
		catch
		{
			return false;
		}
		double nowEstimate = EstimatedGameClock();
		if (nowEstimate <= 0.0)
		{
			AnchorGameClock(raw);
			return false;
		}
		remainingSeconds = raw - nowEstimate;
		return true;
	}

	// Called every tick. Decides whether the last press actually became a cast.
	// A landed cast starts that ability's own cooldown, so the cooldown it shows
	// jumps up. A swallowed press leaves it untouched. Verified presses let the
	// gap between presses shrink; swallowed ones widen it, so the plugin settles
	// on the fastest rate the game really accepts instead of hammering.
	private void ResolvePendingPressLanding(DateTime utcNow)
	{
		RotationAbility pending = _pendingPressAbility;
		if (pending == null)
		{
			return;
		}
		double remaining;
		if (!TryReadAbilityRemaining(pending, out remaining))
		{
			_pendingPressAbility = null;
			return;
		}
		if (remaining > _pendingPressBaseRemaining + 0.6)
		{
			_pressLandedCount++;
			lock (_blockedTargetLock)
			{
				_targetDropCount.Remove(_pendingPressTargetId);
				_blockedTargetUntilUtc.Remove(_pendingPressTargetId);
			}
			// A landed cast just started this ability's own cooldown, so its
			// ready time minus that cooldown is what the game clock reads right
			// now. That is the most accurate clock sample available, and taking
			// one after every landed cast keeps the "time left" readings honest
			// instead of running many seconds high.
			double landedCooldownSeconds = (pending.CooldownMs > 0) ? (pending.CooldownMs / 1000.0) : 0.0;
			if (landedCooldownSeconds > 0.5)
			{
				double rawAtLanding = remaining + EstimatedGameClock();
				AnchorGameClock(rawAtLanding - landedCooldownSeconds);
			}
			_adaptivePressGapMs -= 150.0;
			if (_adaptivePressGapMs < RotationPressGapMs)
			{
				_adaptivePressGapMs = RotationPressGapMs;
			}
			Log($"PRESS LANDED {pending.Name} (cooldown now {remaining:F1}s, gap {_adaptivePressGapMs:F0}ms)");
			pending.LastConfirmedCastUtc = utcNow;
			NoteLandedPressOnTarget(_pendingPressTargetId, _pendingPressTargetName, utcNow);
			_pendingPressAbility = null;
			return;
		}
		if ((utcNow - _pendingPressUtc).TotalMilliseconds >= 600.0)
		{
			_pressDroppedCount++;
			// A dropped press only means the game was busy (or the shot
			// missed its beat). It is not proof that the game refused the
			// target, so it must not block the target. Real refusals come from
			// the game message, the action result, the map check and the
			// no-damage rule.
			// A dropped press only means the game was busy. Do not retry the same
			// ability at once: put it at the back of the queue (the fire list is
			// sorted oldest-first) so the other ready abilities go first.
			pending.LastFired = utcNow;
			// A dropped press only costs the time spent waiting for it. Keep the
			// gap short so one lost press cannot stall the next AoE for over a
			// second; the game ignores presses it cannot take.
			_adaptivePressGapMs += 75.0;
			if (_adaptivePressGapMs > 650.0)
			{
				_adaptivePressGapMs = 650.0;
			}
			Log($"PRESS DROPPED {pending.Name} (nothing cast, gap {_adaptivePressGapMs:F0}ms)");
			_pendingPressAbility = null;
			return;
		}
		if ((utcNow - _lastPressStatsUtc).TotalSeconds >= 30.0)
		{
			_lastPressStatsUtc = utcNow;
			Log($"PRESS STATS landed={_pressLandedCount} dropped={_pressDroppedCount} gap={_adaptivePressGapMs:F0}ms");
		}
	}

	private int? ReadSelfInt(uint did)
	{
		try
		{
			IEntity self = _currentEntity;
			if (self == null)
			{
				return null;
			}
			long? val = ReadPropertyLong(self.GetProperty(did));
			if (val.HasValue)
			{
				return (int)val.Value;
			}
			IPropertyCollection detailed = self.DetailedProperties;
			return detailed?.GetInt32PropertyValue(did);
		}
		catch
		{
			return null;
		}
	}

	// Reads the result of the action we just pressed. The game reports 2
	// (failed) or 1 (interrupted) when the action was refused, for example a
	// shot into a hill, even when the ability still went on cooldown and no
	// message appeared. A failed result skips that target for a few seconds.
	// Action_Agent_m_didLastAction: the DID of the last action the character
	// really performed. A spell this character cast shows up here.
	private const uint ActionLastDid = 268446117u;

	private void NotePressForCastConfirmation(RotationAbility ability)
	{
		if (ability == null)
		{
			return;
		}
		lock (_castPressLock)
		{
			_castPresses.Add(new PendingCastPress { Ability = ability, Utc = DateTime.UtcNow, SeenLastDid = _lastSeenActionDid });
			if (_castPresses.Count > 8)
			{
				_castPresses.RemoveAt(0);
			}
		}
	}

	private RotationAbility FindAbilityByActionDid(long did)
	{
		try
		{
			uint want = (uint)did;
			uint wantCanon = CanonicalDid(want);
			foreach (RotationAbility ability in Rotation.Concat(NukeRotation).Concat(BuffOrder).Concat(Emergency).Concat(ToggleBuffs))
			{
				if (ability == null || !ability.ReferenceDid.HasValue || ability.ReferenceDid.Value == 0)
				{
					continue;
				}
				uint refDid = ability.ReferenceDid.Value;
				if (refDid == want || CanonicalDid(refDid) == wantCanon)
				{
					return ability;
				}
			}
		}
		catch
		{
		}
		return null;
	}

	// Matches an action DID the game reported to a recent press and confirms it.
	// A stolen spell (SLA) shows the DID of the spell it copies, so when no press
	// matches the DID directly, a recent press whose name contains the matched
	// ability name counts (for example "Stolen Spell - Magic Missile").
	private bool TryConfirmActionDid(long actionDid, DateTime utcNow)
	{
		if (actionDid == 0)
		{
			return false;
		}
		lock (_castPressLock)
		{
			for (int i = _castPresses.Count - 1; i >= 0; i--)
			{
				PendingCastPress press = _castPresses[i];
				if ((utcNow - press.Utc).TotalSeconds > 2.0 || press.Ability == null)
				{
					continue;
				}
				if (press.Ability.ReferenceDid.HasValue && press.Ability.ReferenceDid.Value != 0)
				{
					uint want = press.Ability.ReferenceDid.Value;
					uint wantCanon = CanonicalDid(want);
					if (actionDid == want || actionDid == wantCanon)
					{
						ConfirmCastPress(i, utcNow);
						return true;
					}
				}
			}
			RotationAbility named = FindAbilityByActionDid(actionDid);
			if (named != null && !string.IsNullOrEmpty(named.Name))
			{
				for (int j = _castPresses.Count - 1; j >= 0; j--)
				{
					PendingCastPress press2 = _castPresses[j];
					if ((utcNow - press2.Utc).TotalSeconds > 2.0 || press2.Ability == null || press2.Ability == named)
					{
						continue;
					}
					string name = press2.Ability.Name;
					if (!string.IsNullOrEmpty(name) && name.IndexOf(named.Name, StringComparison.OrdinalIgnoreCase) >= 0)
					{
						ConfirmCastPress(j, utcNow);
						return true;
					}
				}
			}
		}
		return false;
	}

	private void ConfirmCastPress(int index, DateTime utcNow)
	{
		PendingCastPress press = _castPresses[index];
		press.Ability.LastConfirmedCastUtc = utcNow;
		Log($"CAST LANDED {press.Ability.Name} (game action seen)");
		_castPresses.RemoveAt(index);
	}

	// Confirms a press for the HUD cooldown only when the game shows that action
	// was really performed. Any press from the last 2 seconds can match, so a
	// slow cast does not lose its match when the next ability is pressed first.
	private void CheckPressCastConfirmation(DateTime utcNow)
	{
		try
		{
			IEntity self = _currentEntity;
			if (self == null)
			{
				return;
			}
			// Only a NEW action counts as a cast. The current-action value stays set
			// after a cast ends, so reading it without a change would confirm every
			// press, even presses the game refuses.
			long? last = ReadPropertyLong(self.GetProperty(ActionLastDid));
			long lastVal = last.GetValueOrDefault();
			if (lastVal != 0L && lastVal != _lastSeenActionDid)
			{
				_lastSeenActionDid = lastVal;
				RotationAbility named = FindAbilityByActionDid(lastVal);
				Log(named != null ? $"ACTION 0x{lastVal:X8} = [{named.Name}]" : $"ACTION 0x{lastVal:X8} = unknown action");
				TryConfirmActionDid(lastVal, utcNow);
			}
			lock (_castPressLock)
			{
				_castPresses.RemoveAll((PendingCastPress p) => (utcNow - p.Utc).TotalSeconds > 2.0);
			}
		}
		catch
		{
		}
	}

	private void PollActionOutcome(DateTime utcNow)
	{
		try
		{
			CheckPressCastConfirmation(utcNow);
			if (_outcomeSettled || _outcomeAtUtc == DateTime.MinValue)
			{
				return;
			}
			if ((utcNow - _outcomeAtUtc).TotalSeconds > ActionOutcomeWindowSeconds)
			{
				_outcomeSettled = true;
				return;
			}
			int? seq = ReadSelfInt(ActionCurrentDid);
			if (!seq.HasValue || seq.Value == 0 || seq.Value == _outcomeSeq)
			{
				return;
			}
			int? result = ReadSelfInt(ActionResultDid);
			if (!result.HasValue || result.Value == 0)
			{
				return;
			}
			_outcomeSettled = true;
			_outcomeSeq = seq.Value;
			if (result.Value == 3)
			{
				return;
			}
			if (result.Value != 1 && result.Value != 2)
			{
				return;
			}
			ulong tid = _outcomeTargetId;
			if (tid == 0UL || IsTargetBlocked(tid))
			{
				return;
			}
			Log($"CAST FAILED [{_outcomeTargetName}] id={tid} result={result.Value} — game refused the action, skipping target for {TargetBlockSeconds:F0}s");
			BlockTargetArea(tid, utcNow.AddSeconds(TargetBlockSeconds));
		}
		catch
		{
		}
	}

	// Watches the target's hit points across landed casts. If several casts
	// land and the hit points never drop, the target is not really being hit.
	private void NoteLandedPressOnTarget(ulong targetId, string name, DateTime utcNow)
	{
		try
		{
			if (targetId == 0UL)
			{
				return;
			}
			IEntity entity = FindEntityById(targetId);
			if (entity == null || !entity.HitPoints_Current.HasValue)
			{
				return;
			}
			int hp = entity.HitPoints_Current.Value;
			if (hp <= 0)
			{
				return;
			}
			if (targetId != _hpWatchTargetId || hp != _hpWatchHp)
			{
				_hpWatchTargetId = targetId;
				_hpWatchHp = hp;
				_hpWatchSinceUtc = utcNow;
				_hpWatchLanded = 1;
				return;
			}
			_hpWatchLanded++;
			double secs = (utcNow - _hpWatchSinceUtc).TotalSeconds;
			if (secs >= TargetNoDamageSeconds && _hpWatchLanded >= TargetNoDamageMinLanded)
			{
				Log($"TARGET BLOCKED [{name}] id={targetId} — no damage in {secs:F1}s of attacking ({_hpWatchLanded} casts landed), skipping it for {TargetNoDamageBlockSeconds:F0}s");
				BlockTargetArea(targetId, utcNow.AddSeconds(TargetNoDamageBlockSeconds), null, 0.0);
				_hpWatchTargetId = 0UL;
				_hpWatchLanded = 0;
			}
		}
		catch
		{
		}
	}


	private IEntity FindEntityById(ulong instanceId)
	{
			IEntity selected = _selectedObject;
			if (selected != null && selected.InstanceId == instanceId)
			{
				return selected;
			}
			IReadOnlyList<IEntity> list = _entities;
			if (list != null)
			{
				foreach (IEntity item in list)
				{
					if (item != null && item.InstanceId == instanceId)
					{
						return item;
					}
				}
			}
			return null;
		}

		// Blocks the target plus any counted enemy standing near it (for example
		// two monsters behind the same closed door) so auto-target does not jump
		// from one blocked target to the other.
			private void PluginSelect(ulong id)
		{
			_pluginSelectId = id;
			_pluginSelectUtc = DateTime.UtcNow;
			_gameDataProvider?.SelectObject(id);
		}

		private bool BlockTargetArea(ulong targetId, DateTime until, Vector3? holdPos = null, double areaRadius = 5.0)
		{
			// A manually selected target is never blocked: the player chose it.
			try
			{
				if (targetId != 0UL && targetId == _manualTargetId && _manualTargetId != 0UL && (_gameDataProvider?.GetSelectedObjectId() ?? 0UL) == _manualTargetId)
				{
					return false;
				}
			}
			catch
			{
			}
			DateTime holdUntil = holdPos.HasValue ? DateTime.MaxValue : DateTime.MinValue;
			IEntity blockedEntity = FindEntityById(targetId);
			Vector3? blockedPos = blockedEntity != null ? GetEntityWorldPosition(blockedEntity) : null;
			lock (_blockedTargetLock)
			{
				_blockedTargetUntilUtc[targetId] = until;
				_targetDropCount[targetId] = 0;
				if (holdPos.HasValue && blockedPos.HasValue)
				{
					_alertHoldBlocked[targetId] = (holdUntil, holdPos.Value, blockedPos.Value);
				}
			}
			try
			{
				if (!blockedPos.HasValue || areaRadius <= 0.0)
				{
					return true;
				}
				int extra = 0;
				IReadOnlyList<IEntity> list = _entities;
				if (list == null)
				{
					return true;
				}
				foreach (IEntity item in list)
				{
					if (item == null || item.InstanceId == 0UL || item.InstanceId == targetId || !IsCountedEnemy(item))
					{
						continue;
					}
					Vector3? pos = GetEntityWorldPosition(item);
					if (pos.HasValue && Distance(blockedPos.Value, pos.Value) <= areaRadius)
					{
						lock (_blockedTargetLock)
						{
							_blockedTargetUntilUtc[item.InstanceId] = until;
							if (holdPos.HasValue && pos.HasValue)
							{
								_alertHoldBlocked[item.InstanceId] = (holdUntil, holdPos.Value, pos.Value);
							}
						}
						extra++;
					}
				}
				if (extra > 0)
				{
					Log($"TARGET BLOCKED area: {extra} nearby enemy(ies) within 5u also skipped");
				}
			}
			catch
			{
			}
			return true;
		}

	private bool IsTargetBlocked(ulong instanceId)
	{
		if (instanceId == 0UL)
		{
			return false;
		}
		lock (_blockedTargetLock)
		{
			if (_blockedTargetUntilUtc.TryGetValue(instanceId, out DateTime until))
			{
				if (DateTime.UtcNow < until)
				{
					return true;
				}
				_blockedTargetUntilUtc.Remove(instanceId);
			}
			if (_alertHoldBlocked.TryGetValue(instanceId, out (DateTime Until, Vector3 PlayerPos, Vector3 TargetPos) hold))
			{
				// A wall/door block from the game stays in force until the mob
				// itself moves. Moving the player does not clear it: the mob is
				// still behind the same wall and must never be auto-selected
				// again while it stands there.
				if (IsTargetAtHeldPosition(instanceId, hold.TargetPos, AlertHoldTargetMove))
				{
					return true;
				}
				_alertHoldBlocked.Remove(instanceId);
			}
			return false;
		}
	}

	// True while the mob is still at (or near) the place where the game last
	// said it could not be hit. If the mob is not in the entity list at all its
	// movement cannot be checked, so the block stays.
	private bool IsTargetAtHeldPosition(ulong instanceId, Vector3 worldPos, float maxDistance)
	{
		try
		{
			IEntity entity = FindEntityById(instanceId);
			Vector3? pos = entity != null ? GetEntityWorldPosition(entity) : null;
			if (pos.HasValue)
			{
				return Distance(pos.Value, worldPos) <= maxDistance;
			}
		}
		catch
		{
		}
		return true;
	}



	// The game raises "Failed Action: <name> is blocked by the Door." as an
	// alert pop-up. When the alert says a cast was blocked, out of range or
	// had no line of sight, remember the currently selected target as blocked.
	private void HandleGameAlert(IAddAlert alert)
	{
		try
		{
			if (alert == null)
			{
				return;
			}
			string title = alert.Title ?? "";
			string desc = alert.Description ?? "";
			string text = (title + " " + desc).Trim();
			if (text.Length == 0)
			{
				return;
			}
			string lower = text.ToLowerInvariant();
			// "not facing" is a turn problem, not a wall. It must not block the
			// target, or auto-target skips a visible mob for the whole timer.
			// "Soul Stone Out of Range" is a raise message, not a refused cast.
			if (lower.Contains("soul stone"))
			{
				return;
			}
			// Out of spell points: stop SP-costing casts for 3 seconds so the
			// rotation does not keep pressing a spell the game refuses.
			if (lower.Contains("not enough spell points") || lower.Contains("insufficient spell points"))
			{
				_spBlockedUntilUtc = DateTime.UtcNow.AddSeconds(3.0);
				Log($"ALERT: out of spell points ({title}) — pausing SP abilities 3s");
				return;
			}
			bool failedAction = lower.Contains("failed action") || lower.Contains("attack");
			bool rangeTerms = lower.Contains("out of range") || lower.Contains("too far");
			bool blocked = lower.Contains("blocked") || lower.Contains("door") || lower.Contains("wall")
				|| lower.Contains("line of sight") || (rangeTerms && failedAction)
				|| lower.Contains("can't see") || lower.Contains("cannot see");
			if (!blocked)
			{
				return;
			}
			// Range messages clear as soon as you walk closer; only wall/door
			// messages hold the target in place until the player moves.
			bool losBlocked = lower.Contains("blocked") || lower.Contains("door") || lower.Contains("wall")
				|| lower.Contains("line of sight") || lower.Contains("can't see") || lower.Contains("cannot see");
			Log($"ALERT: {title} | {desc}");
			if (_lastEmergencyHealTargetId != 0UL && (DateTime.UtcNow - _lastEmergencyHealFireUtc).TotalSeconds <= 1.0)
			{
				// The refused action was our emergency heal. Pause heals on
				// that member for a few seconds. Without this the heal retries
				// every tick, the game refuses every time, and HP never moves.
				DateTime until = DateTime.UtcNow.AddSeconds(3.0);
				DateTime prevUntil;
				if (!_partyHealBlockedUntil.TryGetValue(_lastEmergencyHealTargetId, out prevUntil) || until > prevUntil)
				{
					_partyHealBlockedUntil[_lastEmergencyHealTargetId] = until;
					Log($"EMERGENCY HEAL target id={_lastEmergencyHealTargetId} refused by game ({title}) — pausing heals on them for 3s");
				}
				return;
			}
			ulong targetId = _gameDataProvider?.GetSelectedObjectId() ?? 0UL;
			if (targetId == 0UL && _lastAttackTargetId != 0UL && (DateTime.UtcNow - _lastAttackTargetUtc).TotalSeconds <= 5.0)
			{
				// The selection is gone by the time the refusal pops up (the
				// player deselected or the game cleared it). Use the mob the
				// refused cast was actually aimed at.
				targetId = _lastAttackTargetId;
			}
			if (targetId == 0UL)
			{
				return;
			}
			Vector3? holdPos = null;
			if (losBlocked)
			{
				Vector3? selfPos = GetEntityWorldPosition(_currentEntity);
				if (selfPos.HasValue)
				{
					holdPos = selfPos;
				}
			}
			// A line-of-sight refusal belongs to this one mob only: a pack that
			// stands close together must not all be skipped from one message.
			bool applied = BlockTargetArea(targetId, losBlocked ? DateTime.MinValue : DateTime.UtcNow.AddSeconds(AlertBlockSeconds), holdPos, losBlocked ? 0.0 : 5.0);
			string alertTargetName = _selectedObject?.Name ?? FindEntityById(targetId)?.Name ?? "?";
			if (applied)
			{
				Log($"TARGET BLOCKED [{alertTargetName}] id={targetId} by game message — {(losBlocked ? "skipping until it moves" : $"skipping it for {AlertBlockSeconds:F0}s")}");
			}
			else
			{
				Log($"BLOCK SKIPPED [{alertTargetName}] id={targetId} — manual target, full rotation");
			}
		}
		catch
		{
		}
	}

	private bool AbilityTimerSaysCooling(RotationAbility ability)
	{
		if (ability == null || !ability.ReferenceDid.HasValue)
		{
			return false;
		}
		uint did = ability.CooldownTimerDid2;
		if (did == 0u || did == GameTimeDid)
		{
			return false;
		}
		IEntity current = _currentEntity;
		if (current == null)
		{
			return false;
		}
		uint key = ability.ReferenceDid.Value;
		AbilityTimerState state;
		lock (_cacheLock)
		{
			if (!_abilityTimerStates.TryGetValue(key, out state))
			{
				state = new AbilityTimerState();
				_abilityTimerStates[key] = state;
			}
		}
		double raw;
		try
		{
			IProperty property = current.GetProperty(did);
			if (property?.Value == null)
			{
				return false;
			}
			raw = Convert.ToDouble(property.Value);
		}
		catch
		{
			return false;
		}
		DateTime utcNow = DateTime.UtcNow;
		double nowEstimate = EstimatedGameClock();
		if (nowEstimate <= 0.0)
		{
			AnchorGameClock(raw);
			return false;
		}
		double remaining = raw - nowEstimate;
		if (remaining <= 0.5)
		{
			// Ready. The timer holds "now" for a usable ability, which makes it a
			// free clock sample - use it to keep the estimate fresh.
			AnchorGameClock(raw);
			if (state.Cooling)
			{
				state.Cooling = false;
				if (state.CoolingSinceUtc != DateTime.MinValue)
				{
					double lasted = (utcNow - state.CoolingSinceUtc).TotalMilliseconds;
					Log($"CDTIMER [{ability.Name}] ready again after {lasted:F0}ms");
					state.CoolingSinceUtc = DateTime.MinValue;
				}
			}
			return false;
		}
		// A real cooldown never lasts longer than the ability's own CD(s) value
		// plus a little slack. Anything bigger means the clock estimate has
		// drifted behind (loading screens, script pauses, idle time all stretch
		// the gap), which used to make every ability look like it was still
		// cooling for minutes and stopped autocast entirely. Treat a value that
		// far out as a fresh clock sample and let the ability try.
		double expectedMax = (((ability.CooldownMs > 0L) ? ((double)ability.CooldownMs / 1000.0) : 10.0) + 15.0);
		if (expectedMax < 30.0)
		{
			expectedMax = 30.0;
		}
		if (remaining > expectedMax)
		{
			_gameClockAnchorValue = raw;
			_gameClockAnchorUtc = utcNow;
			if (state.Cooling)
			{
				state.Cooling = false;
				state.CoolingSinceUtc = DateTime.MinValue;
			}
			return false;
		}
		if (!state.Cooling)
		{
			state.Cooling = true;
			state.CoolingSinceUtc = utcNow;
			Log($"CDTIMER [{ability.Name}] cooling, about {remaining:F1}s left");
		}
		return true;
	}

	// The timer properties hold absolute timestamps in a game clock we cannot
	// read directly, but that clock advances at real time while playing. So keep
	// an anchor (a known clock value plus the wall time it was taken at) and
	// extrapolate from it. A usable ability's timer reads "now", so every ready
	// ability refreshes the anchor.
	private void AnchorGameClock(double value)
	{
		if (value <= 0.0)
		{
			return;
		}
		if (value >= _gameClockAnchorValue)
		{
			_gameClockAnchorValue = value;
			_gameClockAnchorUtc = DateTime.UtcNow;
		}
	}

	private double EstimatedGameClock()
	{
		if (_gameClockAnchorValue <= 0.0 || _gameClockAnchorUtc == DateTime.MinValue)
		{
			return 0.0;
		}
		return _gameClockAnchorValue + (DateTime.UtcNow - _gameClockAnchorUtc).TotalSeconds;
	}

	// The clock estimate is only worth trusting for a short while after a real
	// sample of it, such as the one taken from a landed cast. Outside that
	// window the "time left" numbers drift and must not decide anything.
	private bool GameClockIsFresh(double maxAgeSeconds)
	{
		return _gameClockAnchorValue > 0.0 && _gameClockAnchorUtc != DateTime.MinValue && (DateTime.UtcNow - _gameClockAnchorUtc).TotalSeconds <= maxAgeSeconds;
	}

	private bool IsOnCooldownForAutocast(RotationAbility ability)
	{
		if (ability == null)
		{
			return true;
		}
		if (ability.ReferenceDid.GetValueOrDefault() == 0)
		{
			return false;
		}
		// Per-ability readiness straight from the game. If this ability's own
		// timer still shows it recovering, skip it so its press slot goes to an
		// ability that can actually be used right now. Before this, every
		// ability got an equal share of presses and most of them were thrown
		// away by the game, which is why one ability could sit ready for seconds.
		// The per-ability timer reading used to block here. It is not reliable
		// enough for that: it made 6 second abilities claim 26 seconds were left
		// and flipped between "ready" and "cooling" inside the same second, so
		// abilities sat idle long after the game would have accepted them. It is
		// still called so the CDTIMER log lines keep working, but it no longer
		// decides anything.
		AbilityTimerSaysCooling(ability);
		bool clockTrusted = GameClockIsAdvancing();
		// Short spacing floor. A refused press costs nothing in game, so there is
		// no reason to sit out a long invented cooldown; the real limit is the
		// global recast, which is tracked from confirmed hotbar uses below.
		double spacingFloorMs = clockTrusted ? 250.0 : 400.0;
		if (ability.LastFired != default(DateTime) && (DateTime.UtcNow - ability.LastFired).TotalMilliseconds < spacingFloorMs)
		{
			return true;
		}
		if (GetEntityCooldownMs(ability) > 0L)
		{
			return true;
		}
		// Pacing is the same whether or not the in-game clock ticks: one press at
		// a time across the whole rotation. Pressing two abilities in the same
		// instant just gets the second one swallowed.
		// The clock is frozen, so individual cooldowns cannot be read. The only
		// pacing is one press attempt at a time across the whole rotation,
		// longest-waiting first, separated by RotationPressGapMs. There is no
		// user setting for this any more - the plugin just tries as fast as the
		// game can take it and the game decides which attempt lands.
		if (_pendingPressAbility != null)
		{
			// A press is still unconfirmed. Pressing again now could replace the
			// pending request before the game performs it, so wait until it has
			// either landed or been written off.
			return true;
		}
		// If this ability's own timer still shows it recovering, do not spend a
		// press on it - the game would only refuse it and that press is lost.
		// This relies on a freshly sampled clock; when the clock is stale, or
		// when the reading claims an impossibly long wait, it is ignored so an
		// ability can never be locked out.
		if (GameClockIsFresh(4.0))
		{
			double remainingForGate;
			if (TryReadAbilityRemaining(ability, out remainingForGate))
			{
				double gateCap = ((ability.CooldownMs > 0) ? (ability.CooldownMs / 1000.0) : 10.0) + 5.0;
				if (remainingForGate > 0.35 && remainingForGate <= gateCap)
				{
					return true;
				}
			}
		}
		double spacing = _adaptivePressGapMs;
		DateTime lastActivity = _lastRotationFireUtc;
		if (_lastHotbarUsageUtc > lastActivity)
		{
			lastActivity = _lastHotbarUsageUtc;
		}
		return lastActivity != DateTime.MinValue && (DateTime.UtcNow - lastActivity).TotalMilliseconds < spacing;
	}

	private long GetEntityCooldownMs(RotationAbility ability)
	{
		uint valueOrDefault = ability.ReferenceDid.GetValueOrDefault();
		double num = double.NaN;
		if (valueOrDefault != 0)
		{
			lock (_cacheLock)
			{
				if (_cooldownCache.TryGetValue(valueOrDefault, out (double, DateTime, double) value))
				{
					double totalSeconds = (DateTime.UtcNow - value.Item2).TotalSeconds;
					double num2 = value.Item1 - totalSeconds;
					if (num2 > 0.0)
					{
						return (long)(num2 * 1000.0);
					}
					num = value.Item3;
					_cooldownCache.Remove(valueOrDefault);
				}
			}
		}
		try
		{
			IGameDataProvider gameDataProvider = _gameDataProvider;
			if (gameDataProvider == null)
			{
				return 0L;
			}
			IEntity currentCharacter = _currentEntity;
			if (currentCharacter == null)
			{
				return 0L;
			}
			double num3 = 0.0;
			IProperty property = currentCharacter.GetProperty(GameTimeDid);
			if (property != null)
			{
				try
				{
					object gameTimeVal = property.Value;
					if (gameTimeVal != null)
					{
						num3 = Convert.ToDouble(gameTimeVal);
					}
				}
				catch
				{
				}
			}
			if (num3 <= 0.0)
			{
				return 0L;
			}
			// No timer DIDs means there is nothing to wait for - skip the
			// property lookup loop entirely (runs every 20 ms autocast tick).
			if (ability.CooldownTimerDid1 == 0 && ability.CooldownTimerDid2 == 0 && ability.CooldownTimerDid3 == 0)
			{
				return 0L;
			}
			if (!double.IsNaN(num) && Math.Abs(num3 - num) < 0.01)
			{
				if ((DateTime.UtcNow - _lastCooldownStaleLogTime).TotalSeconds >= 30.0)
				{
					_lastCooldownStaleLogTime = DateTime.UtcNow;
					Log($"COOLDOWN [{ability.Name}] gameTime stale (still {num3:F1}) - expired, ready");
				}
				return 0L;
			}
			uint[] array = new uint[3] { ability.CooldownTimerDid1, ability.CooldownTimerDid2, ability.CooldownTimerDid3 };
			uint[] array2 = array;
			uint[] array3 = array2;
			foreach (uint num4 in array3)
			{
				if (num4 == 0 || num4 == GameTimeDid)
				{
					continue;
				}
				IProperty property2 = currentCharacter.GetProperty(num4);
				if (property2 == null)
				{
					continue;
				}
				double num5 = 0.0;
				try
				{
					num5 = Convert.ToDouble(property2.Value);
				}
				catch
				{
				}
				if (num5 > num3)
				{
					double num6 = num5 - num3;
					// Guard against a mis-read timer: anything claiming more than
					// five minutes left is treated as garbage rather than being
					// allowed to lock that ability out permanently.
					if (num6 > 300.0)
					{
						continue;
					}
					long result = (long)(num6 * 1000.0);
					if (CooldownDiagEnabled) { try { System.IO.File.AppendAllText(System.IO.Path.Combine(RotationHelperPlugin.AppDataDir, "cdiag.log"), $"[{DateTime.Now:HH:mm:ss.fff}] CD [{ability.Name}] did=0x{num4:X8} timer={num5:F2} gameTime={num3:F2} result={result}ms\r\n"); } catch {} }
					lock (_cacheLock)
					{
						_cooldownCache[valueOrDefault] = (num6, DateTime.UtcNow, num3);
					}
					return result;
				}
				else
				{
					if (CooldownDiagEnabled) { try { System.IO.File.AppendAllText(System.IO.Path.Combine(RotationHelperPlugin.AppDataDir, "cdiag.log"), $"[{DateTime.Now:HH:mm:ss.fff}] CD [{ability.Name}] did=0x{num4:X8} timer={num5:F2} gameTime={num3:F2} (timer<=gameTime, skip)\r\n"); } catch {} }
				}
			}
		}
		catch (Exception ex)
		{
			Log("GetEntityCooldownMs error: " + ex.Message);
		}
		return 0L;
	}

	internal long GetRemainingCooldownMs(RotationAbility ability)
	{
		if (ability.CooldownTimerDid1 == 0 && ability.CooldownTimerDid2 == 0 && ability.CooldownTimerDid3 == 0)
		{
			RefreshAbilityTimerDids(ability);
		}
		long entityCooldownMs = GetEntityCooldownMs(ability);
		if (entityCooldownMs > 0L)
		{
			return entityCooldownMs;
		}
		// Nothing readable from the game, so report the remaining share of the
		// rotation-wide cast spacing instead of the manual CD(s) estimate - that
		// estimate is what used to make a held trigger sleep for seconds.
		double spacing = _adaptivePressGapMs;
		DateTime lastActivity = _lastRotationFireUtc;
		if (_lastHotbarUsageUtc > lastActivity)
		{
			lastActivity = _lastHotbarUsageUtc;
		}
		if (lastActivity == DateTime.MinValue)
		{
			return 0L;
		}
		double elapsed = (DateTime.UtcNow - lastActivity).TotalMilliseconds;
		double remaining = spacing - elapsed;
		return (remaining > 0.0) ? ((long)remaining) : 0L;
	}

	// Cooldown shown on the HUD. Uses only this ability's own game timer or its
	// own manual recast time from its last cast. Unlike GetRemainingCooldownMs
	// it never adds the shared cast spacing, so one cast does not make every
	// ability look like it is cooling down.
	internal long GetDisplayCooldownMs(RotationAbility ability)
	{
		if (ability == null)
		{
			return 0L;
		}
		if (ability.CooldownTimerDid1 == 0 && ability.CooldownTimerDid2 == 0 && ability.CooldownTimerDid3 == 0)
		{
			RefreshAbilityTimerDids(ability);
		}
		long entityCooldownMs = GetEntityCooldownMs(ability);
		if (entityCooldownMs > 0L)
		{
			return entityCooldownMs;
		}
		// No game timer: count from the last cast the game accepted, never from
		// a press that may have been swallowed.
		if (ability.CooldownMs > 0L && ability.LastConfirmedCastUtc != default(DateTime))
		{
			double remaining = (double)ability.CooldownMs - (DateTime.UtcNow - ability.LastConfirmedCastUtc).TotalMilliseconds;
			return (remaining > 0.0) ? (long)remaining : 0L;
		}
		return 0L;
	}

	// Emergency heals must not be attempted (or retargeted) while the spell is
	// still cooling down. Timer DIDs give the exact remaining time; abilities
	// without timer DIDs fall back to a conservative fixed recast guard.
	private bool IsEmergencyHealReady(RotationAbility ability, DateTime utcNow)
	{
		if (ability == null || !ability.ReferenceDid.HasValue || ability.ReferenceDid.Value == 0)
		{
			return false;
		}
		if (ability.CooldownTimerDid1 == 0 && ability.CooldownTimerDid2 == 0 && ability.CooldownTimerDid3 == 0)
		{
			RefreshAbilityTimerDids(ability);
		}
		bool hasTimerDids = ability.CooldownTimerDid1 != 0 || ability.CooldownTimerDid2 != 0 || ability.CooldownTimerDid3 != 0;
		if (hasTimerDids && GetEntityCooldownMs(ability) > 0L)
		{
			return false;
		}
		if (ability.LastFired != default(DateTime))
		{
			double sinceMs = (utcNow - ability.LastFired).TotalMilliseconds;
			if (hasTimerDids)
			{
				if (sinceMs < 500.0)
				{
					return false;
				}
			}
			else if (sinceMs < 1500.0)
			{
				return false;
			}
		}
		return true;
	}

	private void RefreshAbilityTimerDids(RotationAbility ability)
	{
		try
		{
			uint valueOrDefault = ability.ReferenceDid.GetValueOrDefault();
			if (valueOrDefault == 0)
			{
				return;
			}
			IGameDataProvider gameDataProvider = _gameDataProvider;
			if (gameDataProvider == null)
			{
				return;
			}
			IEntity currentCharacter = _currentEntity;
			if (currentCharacter == null || !(currentCharacter.GetProperty(268435457u) is IPropertyMaster propertyMaster))
			{
				return;
			}
			IPropertyCollection propertyCollection = propertyMaster.GetPropertyCollection(valueOrDefault);
			if (propertyCollection != null)
			{
				IProperty property = propertyCollection.GetProperty(268443082u);
				if (property is IUInt32Property iUInt32Property)
				{
					ability.CooldownTimerDid1 = iUInt32Property.UInt32Value.GetValueOrDefault();
				}
				IProperty property2 = propertyCollection.GetProperty(268443078u);
				if (property2 is IUInt32Property iUInt32Property2)
				{
					ability.CooldownTimerDid2 = iUInt32Property2.UInt32Value.GetValueOrDefault();
				}
				IProperty property3 = propertyCollection.GetProperty(268443079u);
				if (property3 is IUInt32Property iUInt32Property3)
				{
					ability.CooldownTimerDid3 = iUInt32Property3.UInt32Value.GetValueOrDefault();
				}
				Log($"RefreshDIDs [{ability.Name}] -> 0x{ability.CooldownTimerDid1:X8}|0x{ability.CooldownTimerDid2:X8}|0x{ability.CooldownTimerDid3:X8}");
			}
		}
		catch (Exception ex)
		{
			Log("RefreshDIDs error [" + ability.Name + "]: " + ex.Message);
		}
	}

	private bool MeetsConditions(RotationAbility ability)
	{
		if (ability.RequiredBuffDid != 0)
		{
			bool flag = false;
			try
			{
				flag = BuffManager != null && BuffManager.IsEffectActiveByDid(ability.RequiredBuffDid);
			}
			catch
			{
			}
			if (!flag)
			{
				return false;
			}
		}
		if (ability.RequiredDebuffOnTargetDid != 0)
		{
			bool flag2 = false;
			try
			{
				IEntity entity = _selectedObject;
				if (entity != null)
				{
					IReadOnlyDictionary<int, IActiveEffect> readOnlyDictionary2 = _gameDataProvider?.GetActiveEffects();
					if (readOnlyDictionary2 != null)
					{
						foreach (KeyValuePair<int, IActiveEffect> item2 in readOnlyDictionary2)
						{
							if (item2.Value.EffectDid == (int)ability.RequiredDebuffOnTargetDid)
							{
								flag2 = true;
								break;
							}
						}
					}
				}
			}
			catch
			{
			}
			if (!flag2)
			{
				return false;
			}
		}
		return true;
	}

	private RotationAbility PickBestAbility(List<RotationAbility> candidates)
	{
		if (candidates.Count == 0)
		{
			return null;
		}
		if (candidates.Count == 1)
		{
			return candidates[0];
		}
		DateTime utcNow = DateTime.UtcNow;
		// Pack detection: when a clustered pack is present (clustered count >= AoeThreshold),
		// prefer abilities that require multiple nearby enemies (MinNearbyEnemies > 0).
		bool pack = false;
		try
		{
			int thr = (_config != null && _config.AoeThreshold > 0) ? _config.AoeThreshold : 2;
			pack = CountClusteredEnemies() >= thr;
		}
		catch { }
		if (pack)
		{
			var packFirst = candidates.Where(a => a.MinNearbyEnemies > 0).ToList();
			if (packFirst.Count > 0)
			{
				candidates = packFirst;
			}
		}
		return (from a in candidates
			orderby (utcNow - a.LastFired).TotalMilliseconds descending
			select a).First();
	}

	private string VisibilityCensusReportDetailed(IEntity self, IEntity picked, IReadOnlyCollection<IEntity> source)
	{
		int num = 0;
		int num2 = 0;
		int num3 = 0;
		int num4 = 0;
		int num5 = 0;
		int num8 = 0;
		int num9 = 0;
		string text = string.Empty;
		try
		{
			IReadOnlyCollection<IEntity> readOnlyCollection = ((source != null) ? source : _entities);
			if (readOnlyCollection != null)
			{
				Vector3? vector = null;
				try
				{
					vector = (self != null) ? GetEntityWorldPosition(self) : null;
				}
				catch
				{
					vector = null;
				}
				double num6 = (_config != null) ? ((double)_config.AutoTargetMaxRange) : 0.0;
				foreach (IEntity item in readOnlyCollection)
				{
					try
					{
						if (item == null || item.InstanceId == 0L)
						{
							continue;
						}
						if (self != null && item.InstanceId == self.InstanceId)
						{
							continue;
						}
						if (!IsCountedEnemy(item))
						{
							continue;
						}
						num8++;
				Vector3? vector2 = GetEntityWorldPosition(item);
						if (!vector2.HasValue)
						{
							continue;
						}
						if (vector.HasValue && num6 > 0.0 && Distance(vector.Value, vector2.Value) > num6)
						{
							continue;
						}
						num5++;
						int num7 = ReadEnemyVisibility(item);
						if (num7 == 3)
						{
							num++;
						}
						else if (num7 == 1)
						{
							num2++;
						}
						else if (num7 == 2)
						{
							num3++;
						}
						else
						{
							num4++;
						}
						if (num5 <= 8)
						{
							text = text + ((text.Length == 0) ? " near: " : ", ") + item.Name + "=" + VisibilityName(num7);
						}
					}
					catch
					{
						num9++;
					}
				}
			}
		}
		catch
		{
		}
		if ((DateTime.UtcNow - _lastEngagementLogTime).TotalSeconds >= 2.0)
		{
			_lastEngagementLogTime = DateTime.UtcNow;
			Log("AUTOTARGET ENGAGE:" + EngagementCensusReport(self, source));
		}
		DumpEntityProperties(self, source);
		return string.Concat(" vis: picked=", VisibilityName(ReadEnemyVisibility(picked)), " visible=", num, " invisible=", num2, " concealed=", num3, " unknown=", num4, " examined=", num5, " src=", ((source != null) ? source.Count : -1), " counted=", num8, " threw=", num9, " cens=v3", text);
	}

	internal static uint CanonicalDid(uint did)
	{
		return did & 0xF6FFFFFFu;
	}

	private bool EnsureInvokeSlot(RotationAbility ability)
	{
		if (ability == null || !ability.ReferenceDid.HasValue || ability.ReferenceDid.Value == 0)
		{
			return false;
		}
		if (ability.InvokeBar.HasValue && ability.InvokeSlot.HasValue)
		{
			return true;
		}
		try
		{
			IHotbarSlot[] array = _gameDataProvider?.GetHotbarMap();
			if (array == null)
			{
				return false;
			}
			uint value = CanonicalDid(ability.ReferenceDid.Value);
			foreach (IHotbarSlot hotbarSlot in array)
			{
				if (hotbarSlot == null || hotbarSlot.ShortcutType == 0 || hotbarSlot.ReferenceDid == 0)
				{
					continue;
				}
				if (CanonicalDid(hotbarSlot.ReferenceDid) != value)
				{
					continue;
				}
				if (!hotbarSlot.GetInputAction().HasValue)
				{
					continue;
				}
				ability.InvokeBar = hotbarSlot.Bar;
				ability.InvokeSlot = hotbarSlot.Slot;
				return true;
			}
		}
		catch (Exception ex)
		{
			Log("EnsureInvokeSlot failed: " + ex.Message);
		}
		return false;
	}

	// Exact life state from the SDK. Falls back to hit points when the game
	// has no life-state property for the entity.
	private static bool IsEntityDead(IEntity entity)
	{
		if (entity == null)
		{
			return false;
		}
		try
		{
			LifeState? life = entity.LifeState();
			if (life.HasValue && life.Value != LifeState.Undef)
			{
				return life.Value == LifeState.Dead;
			}
		}
		catch
		{
		}
		return entity.HitPoints_Current.HasValue && entity.HitPoints_Current.Value <= 0;
	}

	private void EnrichClear()
	{
		try
		{
			lock (_enrichLock)
			{
				_enrichedDid.Clear();
			}
		}
		catch
		{
		}
	}

	private void ResetUsesThisRest()
	{
		try
		{
			lock (_lock)
			{
				foreach (RotationAbility a in Rotation.Concat(NukeRotation).Concat(BuffOrder).Concat(Emergency).Concat(ToggleBuffs))
				{
					if (a != null)
					{
						a.UsesThisRest = 0;
					}
				}
			}
		}
		catch
		{
		}
	}

	// True when the ability is a known spell that is not prepared right now
	// (for example after a shrine swap). Refreshes the spellbook sets at most
	// every 5 seconds.
	private bool IsSpellKnownButNotPrepared(RotationAbility ability)
	{
		uint did = ability?.ReferenceDid ?? 0u;
		if (did == 0u || _gameDataProvider == null)
		{
			return false;
		}
		try
		{
			lock (_lock)
			{
				DateTime now = DateTime.UtcNow;
				if ((now - _spellbookRefreshUtc).TotalSeconds >= 5.0)
				{
					_spellbookRefreshUtc = now;
					HashSet<uint> known = new HashSet<uint>();
					HashSet<uint> prepared = new HashSet<uint>();
					IReadOnlyList<ISpellbook> books = _gameDataProvider.GetSpellbooks();
					if (books != null)
					{
						foreach (ISpellbook book in books)
						{
							if (book == null)
							{
								continue;
							}
							if (book.KnownSpells != null)
							{
								foreach (uint d in book.KnownSpells)
								{
									known.Add(d);
								}
							}
							if (book.PreparedSpells != null)
							{
								foreach (uint d in book.PreparedSpells)
								{
									prepared.Add(d);
								}
							}
						}
					}
					_knownSpells = known;
					_preparedSpells = prepared;
				}
				if (_knownSpells.Count == 0)
				{
					return false;
				}
				if (_knownSpells.Contains(did) && !_preparedSpells.Contains(did))
				{
					if (_preparedWarned.Add(did))
					{
						Log($"SKIP [{ability.KeyLabel}] {ability.Name}: spell is known but not prepared");
					}
					return true;
				}
			}
		}
		catch
		{
		}
		return false;
	}

	private bool FireAbility(RotationAbility ability, bool skipCooldown = false, ulong? targetId = null, bool requireInvoke = false)
	{
		if (ability == null)
		{
			return false;
		}
		if (_inPortalSpace)
		{
			return false;
		}
		if (ability.UsesPerRest > 0 && ability.UsesThisRest >= ability.UsesPerRest)
		{
			uint key = ability.ReferenceDid ?? 0u;
			if (key != 0u && _usesWarned.Add(key))
			{
				Log($"SKIP [{ability.KeyLabel}] {ability.Name}: used {ability.UsesThisRest}/{ability.UsesPerRest} per rest");
			}
			return false;
		}
		if (IsSpellKnownButNotPrepared(ability))
		{
			return false;
		}
		if (ability.SPCost > 0 && DateTime.UtcNow < _spBlockedUntilUtc)
		{
			return false;
		}
		if (!skipCooldown && IsOnCooldown(ability))
		{
			return false;
		}
		ulong? selectedId = targetId;
		if (selectedId.HasValue && selectedId.Value == 0)
		{
			selectedId = null;
		}
		if (!selectedId.HasValue)
		{
			try
			{
				ulong? selectedObjectId = _gameDataProvider?.GetSelectedObjectId();
				if (selectedObjectId.HasValue && selectedObjectId.Value != 0)
				{
					selectedId = selectedObjectId;
				}
			}
			catch
			{
			}
		}
		if (selectedId.HasValue && selectedId.Value != 0UL)
		{
			_lastAttackTargetId = selectedId.Value;
			_lastAttackTargetUtc = DateTime.UtcNow;
		}
		if (EnsureInvokeSlot(ability))
		{
			try
			{
				if (_gameDataProvider.InvokeHotbar(ability.InvokeBar.Value, ability.InvokeSlot.Value, selectedId))
				{
					ability.LastFired = DateTime.UtcNow;
					NotePressForCastConfirmation(ability);
					Log($"FIRE [{ability.KeyLabel}] {ability.Name} via InvokeHotbar(Bar{ability.InvokeBar.Value + 1} Slot{ability.InvokeSlot.Value + 1}, target={(selectedId.HasValue ? selectedId.Value.ToString() : "none")})");
					return true;
				}
				Log($"InvokeHotbar refused [{ability.KeyLabel}] {ability.Name} (Bar{ability.InvokeBar.Value + 1} Slot{ability.InvokeSlot.Value + 1}) - on cooldown, skipping");
				return false;
			}
			catch (Exception ex)
			{
				Log("InvokeHotbar failed: " + ex.Message + " - falling back");
			}
		}
		if (ability.ReferenceDid.HasValue && ability.ReferenceDid.Value != 0)
		{
			try
			{
				_gameDataProvider.InvokeAction(CanonicalDid(ability.ReferenceDid.Value), selectedId.GetValueOrDefault());
				ability.LastFired = DateTime.UtcNow;
				NotePressForCastConfirmation(ability);
				Log($"FIRE [{ability.KeyLabel}] {ability.Name} via InvokeAction(0x{CanonicalDid(ability.ReferenceDid.Value):X8}, target={selectedId.GetValueOrDefault()})");
				return true;
			}
			catch (Exception ex)
			{
				Log("InvokeAction failed: " + ex.Message + " - falling back to input simulation");
			}
		}
		// A targeted cast that was not allowed to change the selection must not
		// fall through to key simulation, which would hit whatever is selected.
		if (requireInvoke)
		{
			return false;
		}
		if (ability.CommandValue.HasValue && ability.CommandValue.Value != 0)
		{
			_gameDataProvider?.SendInput(ability.CommandValue.Value);
			ability.LastFired = DateTime.UtcNow;
			NotePressForCastConfirmation(ability);
			Log($"FIRE [{ability.KeyLabel}] {ability.Name} via SendInput(0x{ability.CommandValue.Value:X8})");
			return true;
		}
		if (ability.VirtualKey > 0)
		{
			try
			{
				HotKeyEventArgs key = HotKeyEventArgs.FromKeys(ability.VirtualKey, false, false, false);
				_gameDataProvider?.SendKey(key);
				ability.LastFired = DateTime.UtcNow;
				NotePressForCastConfirmation(ability);
				Log($"FIRE [{ability.KeyLabel}] {ability.Name} via SendKey(0x{ability.VirtualKey:X2})");
				return true;
			}
			catch (Exception ex)
			{
				Log("SendKey failed: " + ex.Message + ", falling back to OS SendInput");
				NativeMethods.SendKeyPress((ushort)ability.VirtualKey);
				ability.LastFired = DateTime.UtcNow;
				NotePressForCastConfirmation(ability);
				Log($"FIRE [{ability.KeyLabel}] {ability.Name} via OS SendInput");
				return true;
			}
		}
		Log($"SKIP [{ability.KeyLabel}] {ability.Name} - no hotbar slot, ReferenceDid, CommandValue or VirtualKey");
		return false;
	}

	internal void TestKeyPress(int vk)
	{
		try
		{
			HotKeyEventArgs key = HotKeyEventArgs.FromKeys(vk, false, false, false);
			_gameDataProvider?.SendKey(key);
			Log($"TestKeyPress(vk=0x{vk:X2})");
		}
		catch (Exception ex)
		{
			Log("TestKeyPress failed: " + ex.Message);
		}
	}

	internal List<HotbarAbility> ScanHotbar()
	{
		List<HotbarAbility> list = new List<HotbarAbility>();
		try
		{
			IHotbarSlot[] array = _gameDataProvider?.GetHotbarMap();
			if (array == null || array.Length == 0)
			{
				Log("Hotbar map empty or unavailable");
				return list;
			}
			IGameDataProvider gameDataProvider = _gameDataProvider;
			IPropertyMaster propertyMaster = gameDataProvider?.PropertyMaster;
			for (int i = 0; i < array.Length; i++)
			{
				IHotbarSlot hotbarSlot = array[i];
				if (hotbarSlot == null)
				{
					continue;
				}
				uint? inputAction = hotbarSlot.GetInputAction();
				uint bar = hotbarSlot.Bar;
				uint slot = hotbarSlot.Slot;
				uint referenceDid = hotbarSlot.ReferenceDid;
				if (!inputAction.HasValue || inputAction.Value == 0)
				{
					Log($"ScanHotbar: slot Bar{bar + 1} Slot{slot + 1} skipped (no command)");
					continue;
				}
				if (referenceDid == 0)
				{
					Log($"ScanHotbar: slot Bar{bar + 1} Slot{slot + 1} skipped (no ReferenceDid)");
					continue;
				}
				string text = LookupNameFromDid(referenceDid, propertyMaster, gameDataProvider);
				if (string.IsNullOrEmpty(text))
				{
					Log($"ScanHotbar: Bar{bar + 1} Slot{slot + 1} — no name found for DID 0x{referenceDid:X8}, marking unknown");
					Log($"  DID 0x{referenceDid:X8} prefix: 0x{(referenceDid & 0xFF000000u) >> 24:X2}");
					try
					{
						IPropertyCollection propertyCollection = propertyMaster?.GetPropertyCollection(referenceDid);
						if (propertyCollection != null)
						{
							try
							{
								Log("  props.Name = \"" + (propertyCollection.Name ?? "(null)") + "\"");
							}
							catch (Exception ex)
							{
								Log("  props.Name threw: " + ex.Message);
							}
							try
							{
								IStringInfoProperty stringInfoProperty = propertyCollection.GetStringInfoProperty(1u);
								Log("  GetStringInfoProperty(1) = " + ((stringInfoProperty != null) ? ("\"" + stringInfoProperty.GetText(propertyMaster, referenceDid, propertyCollection) + "\"") : "null"));
							}
							catch
							{
							}
							try
							{
								IStringProperty stringProperty = propertyCollection.GetStringProperty(1u);
								Log("  GetStringProperty(1) = " + ((stringProperty != null) ? ("\"" + stringProperty.StringValue + "\"") : "null"));
							}
							catch
							{
							}
							Log($"  PropertyMaster props: {propertyCollection.Properties.Count} entries");
							foreach (IProperty property6 in propertyCollection.Properties)
							{
								string text2 = null;
								string text3 = null;
								if (property6 is IStringInfoProperty stringInfoProperty2)
								{
									text2 = stringInfoProperty2.GetText(propertyMaster, referenceDid, propertyCollection);
									text3 = "StringInfo";
								}
								else if (property6 is IStringProperty stringProperty2)
								{
									text2 = stringProperty2.StringValue;
									text3 = "String";
								}
								else if (property6 is IUInt32Property { UInt32Value: var uInt32Value })
								{
									text2 = uInt32Value?.ToString();
									text3 = "U32";
								}
								else if (property6 is IInt32Property { Int32Value: var int32Value })
								{
									text2 = int32Value?.ToString();
									text3 = "I32";
								}
								else if (property6 is IFloatProperty { FloatValue: var floatValue })
								{
									text2 = floatValue?.ToString();
									text3 = "Float";
								}
								else if (property6 is IDoubleProperty { DoubleValue: var doubleValue })
								{
									text2 = doubleValue?.ToString();
									text3 = "Double";
								}
								else if (property6 is IByteProperty { ByteValue: var byteValue })
								{
									text2 = byteValue.ToString();
									text3 = "Byte";
								}
								else
								{
									text3 = "OTHER";
								}
								Log($"    prop[{property6.PropertyId}] via {text3} = \"{text2 ?? "(null)"}\"");
							}
						}
						IPropertyCollection propertyCollection2 = gameDataProvider?.GetWeenieProperties(referenceDid);
						if (propertyCollection2 != null)
						{
							try
							{
								Log("  weenie.Name = \"" + (propertyCollection2.Name ?? "(null)") + "\"");
							}
							catch
							{
							}
							try
							{
								IStringInfoProperty stringInfoProperty3 = propertyCollection2.GetStringInfoProperty(1u);
								Log("  weenie.GetStringInfoProperty(1) = " + ((stringInfoProperty3 != null) ? ("\"" + stringInfoProperty3.GetText(propertyMaster, referenceDid, propertyCollection2) + "\"") : "null"));
							}
							catch
							{
							}
							Log($"  Weenie props: {propertyCollection2.Properties.Count} entries");
							foreach (IProperty property7 in propertyCollection2.Properties)
							{
								string text4 = null;
								string text5 = null;
								if (property7 is IStringInfoProperty stringInfoProperty4)
								{
									text4 = stringInfoProperty4.GetText(propertyMaster, referenceDid, propertyCollection2);
									text5 = "StringInfo";
								}
								else if (property7 is IStringProperty stringProperty3)
								{
									text4 = stringProperty3.StringValue;
									text5 = "String";
								}
								else if (property7 is IUInt32Property { UInt32Value: var uInt32Value2 })
								{
									text4 = uInt32Value2?.ToString();
									text5 = "U32";
								}
								else if (property7 is IInt32Property { Int32Value: var int32Value2 })
								{
									text4 = int32Value2?.ToString();
									text5 = "I32";
								}
								else if (property7 is IFloatProperty { FloatValue: var floatValue2 })
								{
									text4 = floatValue2?.ToString();
									text5 = "Float";
								}
								else if (property7 is IDoubleProperty { DoubleValue: var doubleValue2 })
								{
									text4 = doubleValue2?.ToString();
									text5 = "Double";
								}
								else if (property7 is IByteProperty { ByteValue: var byteValue2 })
								{
									text4 = byteValue2.ToString();
									text5 = "Byte";
								}
								else
								{
									text5 = "OTHER";
								}
								Log($"    weenie[{property7.PropertyId}] via {text5} = \"{text4 ?? "(null)"}\"");
							}
						}
						uint num = referenceDid & 0xFFFFFF;
						if (propertyMaster != null)
						{
							uint[] array2 = new uint[7] { 620763835u, 620763989u, 620762385u, 620830741u, 620835274u, 620795239u, 620756994u };
							uint[] array3 = array2;
							uint[] array4 = array3;
							uint[] array5 = array4;
							foreach (uint num2 in array5)
							{
								try
								{
									string value = propertyMaster.GetString(num, num2);
									if (!string.IsNullOrEmpty(value))
									{
										Log($"  StringTable[{num2:X8}]({num}) = \"{value}\"");
									}
								}
								catch
								{
								}
							}
						}
						try
						{
							if (propertyCollection != null)
							{
								string effectName = NameGenerator.GetEffectName(propertyMaster, propertyCollection, propertyCollection);
								if (!string.IsNullOrEmpty(effectName))
								{
									Log("  NameGenerator.GetEffectName = \"" + effectName + "\"");
								}
								string name = NameGenerator.GetName(propertyMaster, propertyCollection, propertyCollection);
								if (!string.IsNullOrEmpty(name))
								{
									Log("  NameGenerator.GetName = \"" + name + "\"");
								}
							}
						}
						catch
						{
						}
						try
						{
							if (propertyCollection2 != null)
							{
								string effectName2 = NameGenerator.GetEffectName(propertyMaster, propertyCollection2, propertyCollection2);
								if (!string.IsNullOrEmpty(effectName2))
								{
									Log("  Weenie.NameGenerator.GetEffectName = \"" + effectName2 + "\"");
								}
								string name2 = NameGenerator.GetName(propertyMaster, propertyCollection2, propertyCollection2);
								if (!string.IsNullOrEmpty(name2))
								{
									Log("  Weenie.NameGenerator.GetName = \"" + name2 + "\"");
								}
							}
						}
						catch
						{
						}
						try
						{
							ulong? num3 = _gameDataProvider?.GetCurrentCharacterId();
							if (num3.HasValue)
							{
								ICharacter characterBuildData = _gameDataProvider.GetCharacterBuildDataAsync(num3.Value).ConfigureAwait(false).GetAwaiter().GetResult();
								if (characterBuildData != null)
								{
									Log($"  CharacterBuildData: {characterBuildData.Properties.Properties.Count} entries");
									try
									{
										Log("  buildData.Name = \"" + (characterBuildData.Name ?? "(null)") + "\"");
									}
									catch
									{
									}
									int num4 = 0;
									foreach (IProperty property8 in characterBuildData.Properties.Properties)
									{
										if (property8 is IStringInfoProperty stringInfoProperty5)
										{
											string text6 = stringInfoProperty5.GetText(propertyMaster, 0u, characterBuildData.Properties);
											if (!string.IsNullOrEmpty(text6) && num4 < 20)
											{
												Log($"  buildData prop[{property8.PropertyId}] (StringInfo) = \"{text6}\"");
												num4++;
											}
										}
										else if (property8 is IStringProperty stringProperty4)
										{
											if (!string.IsNullOrEmpty(stringProperty4.StringValue) && num4 < 20)
											{
												Log($"  buildData prop[{property8.PropertyId}] (String) = \"{stringProperty4.StringValue}\"");
												num4++;
											}
										}
										else if (property8 is IUInt32Property iUInt32Property3 && (property8.PropertyId >= 1879048192 || property8.PropertyId < 256))
										{
											Log($"  buildData prop[{property8.PropertyId}] (U32) = 0x{iUInt32Property3.UInt32Value:X8}");
										}
									}
									if (num4 == 0)
									{
										Log("  buildData: no string properties found");
									}
								}
								else
								{
									Log("  GetCharacterBuildData returned null");
								}
							}
							else
							{
								Log("  GetCurrentCharacterId returned null");
							}
						}
						catch (Exception ex2)
						{
							Log("  GetCharacterBuildData threw: " + ex2.Message);
						}
					}
					catch (Exception ex3)
					{
						Log("  Debug lookup error: " + ex3.Message);
					}
				}
				string text7 = ((!string.IsNullOrEmpty(text)) ? SimplifyName(text) : "Unknown");
				// Phase 3: spell metadata from weenie + SpellMasterProp (master spell)
				int numSchool = 0;
				int numSpCost = 0;
				uint numActionIcon = 0;
				try
				{
					IPropertyCollection weenieProps2 = null;
					try { weenieProps2 = gameDataProvider?.GetWeenieProperties(referenceDid); } catch { }
					IPropertyCollection masterProps2 = null;
					try
					{
						IProperty spmProp = weenieProps2?.GetProperty(268440011u);
						int spm = 0;
						if (spmProp is IInt32Property { Int32Value: var spmIv } && spmIv.HasValue) { spm = spmIv.Value; }
						else if (spmProp is IUInt32Property { UInt32Value: var spmUv } && spmUv.HasValue) { spm = (int)spmUv.Value; }
						if (spm > 0) { masterProps2 = gameDataProvider?.GetWeenieProperties((uint)spm); }
					}
					catch { }
					IPropertyCollection srcProps = masterProps2 ?? weenieProps2;
					if (srcProps != null)
					{
						IProperty pSch = srcProps.GetProperty(268437596u);
						if (pSch is IInt32Property { Int32Value: var sv } && sv.HasValue) { numSchool = sv.Value; }
						else if (pSch is IUInt32Property { UInt32Value: var suv } && suv.HasValue) { numSchool = (int)suv.Value; }
						IProperty pSp = srcProps.GetProperty(268443833u);
						if (pSp is IInt32Property { Int32Value: var spv } && spv.HasValue) { numSpCost = spv.Value; }
						else if (pSp is IUInt32Property { UInt32Value: var spuv } && spuv.HasValue) { numSpCost = (int)spuv.Value; }
						IProperty pIc = srcProps.GetProperty(268442192u);
						if (pIc is IUInt32Property { UInt32Value: var aiv } && aiv.HasValue) { numActionIcon = aiv.Value; }
					}
				}
				catch { }
				long num5 = DetectCooldownFromDescription(referenceDid);
				long num6 = LookupBuffDurationFromTable(text7);
				uint num7 = 0u;
				uint num8 = 0u;
				uint num9 = 0u;
				try
				{
					IPropertyCollection propertyCollection3 = propertyMaster?.GetPropertyCollection(referenceDid);
					if (propertyCollection3 != null)
					{
						IProperty property = propertyCollection3.GetProperty(268443082u);
						if (property is IUInt32Property { UInt32Value: var uInt32Value3 })
						{
							num7 = uInt32Value3.GetValueOrDefault();
						}
						IProperty property2 = propertyCollection3.GetProperty(268443078u);
						if (property2 is IUInt32Property { UInt32Value: var uInt32Value4 })
						{
							num8 = uInt32Value4.GetValueOrDefault();
						}
						IProperty property3 = propertyCollection3.GetProperty(268443079u);
						if (property3 is IUInt32Property { UInt32Value: var uInt32Value5 })
						{
							num9 = uInt32Value5.GetValueOrDefault();
						}
					}
				}
				catch
				{
				}
				if (num7 != 0 || num8 != 0 || num9 != 0)
				{
					try
					{
						IEntity entity = _currentEntity;
						if (entity != null)
						{
							double num10 = 0.0;
							IProperty property4 = entity.GetProperty(GameTimeDid);
							if (property4 != null)
							{
								try
								{
									num10 = Convert.ToDouble(property4);
								}
								catch
								{
								}
							}
							if (num10 > 0.0)
							{
								uint[] array6 = new uint[3] { num7, num8, num9 };
								uint[] array7 = array6;
								uint[] array8 = array7;
								uint[] array9 = array8;
								foreach (uint num11 in array9)
								{
									if (num11 == 0 || num11 == GameTimeDid)
									{
										continue;
									}
									IProperty property5 = entity.GetProperty(num11);
									if (property5 != null)
									{
										double num12 = 0.0;
										try
										{
											num12 = Convert.ToDouble(property5);
										}
										catch
										{
										}
										if (num12 > num10)
										{
											Log($"  Entity cooldown ACTIVE for [{text7}]: {num12 - num10:F1}s remaining");
										}
									}
								}
							}
						}
					}
					catch
					{
					}
				}
				list.Add(new HotbarAbility
				{
					Name = text7,
					BarId = (int)bar,
					SlotId = (int)slot,
					CommandValue = inputAction.GetValueOrDefault(),
					ReferenceDid = referenceDid,
					Index = i,
					CooldownMs = num5,
					BuffDurationMs = num6,
					CooldownTimerDid1 = num7,
					CooldownTimerDid2 = num8,
					CooldownTimerDid3 = num9,
					School = numSchool,
					SPCost = numSpCost,
					ActionIcon = numActionIcon
				});
				Log($"ScanHotbar: Bar{bar + 1} Slot{slot + 1} -> [{text7}] cmd=0x{inputAction.Value:X8} did=0x{referenceDid:X8} cd={((num5 > 0) ? $"{(double)num5 / 1000.0:F1}s" : "?")} dur={((num6 > 0) ? $"{(double)num6 / 1000.0:F0}s" : "?")}");
			}
			Log($"ScanHotbar: found {list.Count} hotbar slots");
		}
		catch (Exception ex4)
		{
			Log("ScanHotbar error: " + ex4.Message);
		}
		return list;
	}


	private string LookupNameFromDid(uint did, IPropertyMaster propMaster, IGameDataProvider gameData)
	{
		try
		{
			if (propMaster != null)
			{
				IPropertyCollection propertyCollection = propMaster.GetPropertyCollection(did);
				if (propertyCollection != null)
				{
					string text = ExtractTextFromProps(propertyCollection, did, propMaster);
					if (!string.IsNullOrEmpty(text))
					{
						return text;
					}
				}
			}
			if (gameData != null)
			{
				IPropertyCollection weenieProperties = gameData.GetWeenieProperties(did);
				if (weenieProperties != null)
				{
					string text2 = ExtractTextFromProps(weenieProperties, did, propMaster);
					if (!string.IsNullOrEmpty(text2))
					{
						return text2;
					}
				}
			}
		}
		catch
		{
		}
		return ChaseDidName(did, propMaster, gameData, new HashSet<uint> { did });
	}

	private string ChaseDidName(uint did, IPropertyMaster propMaster, IGameDataProvider gameData, HashSet<uint> visited)
	{
		try
		{
			IPropertyCollection propertyCollection = propMaster?.GetPropertyCollection(did);
			if (propertyCollection == null)
			{
				return null;
			}
			foreach (IProperty property in propertyCollection.Properties)
			{
				uint? num = null;
				if (property is IUInt32Property { UInt32Value: not null } iUInt32Property)
				{
					num = iUInt32Property.UInt32Value.Value;
				}
				else if (property is IInt32Property { Int32Value: var int32Value } int32Property && int32Value.HasValue && int32Value.Value > 0)
				{
					num = (uint)int32Property.Int32Value.Value;
				}
				if (!num.HasValue)
				{
					continue;
				}
				uint value = num.Value;
				if (value <= 16777216 || value > int.MaxValue || !visited.Add(value))
				{
					continue;
				}
				IPropertyCollection propertyCollection2 = propMaster?.GetPropertyCollection(value);
				string text;
				if (propertyCollection2 != null)
				{
					text = ExtractTextFromProps(propertyCollection2, value, propMaster);
					if (!string.IsNullOrEmpty(text))
					{
						Log($"  ChaseName: DID 0x{did:X8} prop[{property.PropertyId}] -> 0x{value:X8} name=\"{text}\"");
						return text;
					}
				}
				if (gameData != null)
				{
					IPropertyCollection weenieProperties = gameData.GetWeenieProperties(value);
					if (weenieProperties != null)
					{
						text = ExtractTextFromProps(weenieProperties, value, propMaster);
						if (!string.IsNullOrEmpty(text))
						{
							Log($"  ChaseName: DID 0x{did:X8} prop[{property.PropertyId}] -> weenie 0x{value:X8} name=\"{text}\"");
							return text;
						}
					}
				}
				text = ChaseDidName(value, propMaster, gameData, visited);
				if (string.IsNullOrEmpty(text))
				{
					continue;
				}
				Log($"  ChaseName: DID 0x{did:X8} -> 0x{value:X8} -> name=\"{text}\"");
				return text;
			}
		}
		catch
		{
		}
		return null;
	}

	internal static string ExtractTextFromProps(IPropertyCollection props, uint did, IPropertyMaster propMaster)
	{
		try
		{
			if (!string.IsNullOrEmpty(props.Name))
			{
				string text = props.Name.Trim();
				if (!string.IsNullOrEmpty(text))
				{
					return text;
				}
			}
			IStringInfoProperty stringInfoProperty = props.GetStringInfoProperty(1u);
			if (stringInfoProperty != null)
			{
				string text2 = stringInfoProperty.GetText(propMaster, did, props);
				if (!string.IsNullOrEmpty(text2))
				{
					return text2;
				}
			}
			IStringProperty stringProperty = props.GetStringProperty(1u);
			if (stringProperty != null && !string.IsNullOrEmpty(stringProperty.StringValue))
			{
				return stringProperty.StringValue;
			}
		}
		catch
		{
		}
		return null;
	}

	private static string ExtractTextFromProps(IPropertyCollection props, uint did, IPropertyMaster propMaster, string label)
	{
		return ExtractTextFromProps(props, did, propMaster);
	}

	internal HudToggleState[] GetToggleHudStates()
	{
		lock (_lock)
		{
			int count = ToggleBuffs.Count;
			if (count == 0)
			{
				return Array.Empty<HudToggleState>();
			}
			HudToggleState[] array = new HudToggleState[count];
			for (int i = 0; i < count; i++)
			{
				RotationAbility rotationAbility = ToggleBuffs[i];
				uint? referenceDid = rotationAbility.ReferenceDid;
				bool active = ((referenceDid != 1879062547) ? (referenceDid.HasValue && _sessionToggleFired.Contains(rotationAbility.ReferenceDid.Value)) : ((_currentEntity?.InstanceProperties?.GetBytePropertyValue(268442925u)).GetValueOrDefault() > 0));
				array[i] = new HudToggleState
				{
					Name = (rotationAbility.Name ?? string.Empty),
					Active = active
				};
			}
			return array;
		}
	}

	private void CheckAutoAttack()
	{
		if (_config == null || !_config.AutoAttackEnabled)
		{
			return;
		}
		DateTime utcNow = DateTime.UtcNow;
		if ((utcNow - _lastAutoAttackCheck).TotalMilliseconds < 2000.0)
		{
			return;
		}
		_lastAutoAttackCheck = utcNow;
		if ((utcNow - _lastMapChangeTime).TotalMilliseconds < 5000.0 || (utcNow - _lastManualAutoAttackToggle).TotalMilliseconds < 4000.0 || _autoAttackWasFiredThisZone)
		{
			return;
		}
		try
		{
			IEntity entity = _currentEntity;
			if (entity == null || (_lastAutoAttackToggleTime.HasValue && (DateTime.UtcNow - _lastAutoAttackToggleTime.Value).TotalSeconds < 15.0))
			{
				return;
			}
			bool flag = false;
			if ((entity.InstanceProperties?.GetBytePropertyValue(268442925u)).GetValueOrDefault() > 0)
			{
				flag = true;
			}
			if (!flag && _sessionToggleFired.Contains(1879062547u))
			{
				flag = true;
			}
			if (flag)
			{
				return;
			}
			IHotbarSlot hotbarSlot = _cachedAttackSlot;
			if (hotbarSlot == null || _cachedAttackSlotIndex < 0)
			{
				IHotbarSlot[] array = _gameDataProvider?.GetHotbarMap();
				if (array == null)
				{
					Log("CheckAutoAttack: hotbar null");
					return;
				}
				for (int i = 0; i < array.Length; i++)
				{
					if (array[i] != null && array[i].ReferenceDid == 1879062547)
					{
						hotbarSlot = (_cachedAttackSlot = array[i]);
						_cachedAttackSlotIndex = i;
						break;
					}
				}
			}
			if (hotbarSlot == null)
			{
				Log("CheckAutoAttack: Attack slot not found");
				return;
			}
			uint? inputAction = hotbarSlot.GetInputAction();
			if (!inputAction.HasValue || inputAction.Value == 0)
			{
				Log("CheckAutoAttack: slot found but no action");
				return;
			}
			try
			{
				_gameDataProvider?.StartHeldAttack();
				Log("CheckAutoAttack: StartHeldAttack");
			}
			catch (Exception ex)
			{
				Log("CheckAutoAttack: StartHeldAttack failed (" + ex.Message + "), using SendInput");
				_gameDataProvider?.SendInput(inputAction.Value);
			}
			_autoAttackWasFiredThisZone = true;
			_sessionToggleFired.Add(1879062547u);
			_lastAutoAttackToggleTime = DateTime.UtcNow;
			Log("CheckAutoAttack: toggled ON");
		}
		catch (Exception ex)
		{
			Log("AutoAttack error: " + ex.Message);
		}
	}

	private void AutocastTick()
	{
		if (_lastSuccessfulTick.HasValue && (DateTime.UtcNow - _lastSuccessfulTick.Value).TotalSeconds > 15)
		{
			Interlocked.Exchange(ref _autocastTickRunning, 0);
		}
		if (_paused || Interlocked.CompareExchange(ref _autocastTickRunning, 1, 0) != 0)
		{
			return;
		}
		// guard acquired by Interlocked.CompareExchange above
		try
		{
			DateTime utcNow = DateTime.UtcNow;
			ResolvePendingPressLanding(utcNow);
			PollActionOutcome(utcNow);
			AutoLoadCharacterProfileIfChanged();
			CheckAutoAttack();
			if (ToggleBuffs.Count > 0)
			{
				IHotbarSlot[] array = null;
				for (int i = 0; i < ToggleBuffs.Count; i++)
				{
					RotationAbility rotationAbility = ToggleBuffs[i];
					if (!rotationAbility.Autocast || !rotationAbility.ReferenceDid.HasValue || rotationAbility.ReferenceDid == 0 || (_config.AutoAttackEnabled && string.Equals(rotationAbility.Name?.Trim(), "Attack", StringComparison.OrdinalIgnoreCase)))
					{
						continue;
					}
					uint value = rotationAbility.ReferenceDid.Value;
					if ((utcNow - rotationAbility.LastFired).TotalMilliseconds < 500.0 || (utcNow - _lastHotbarUsageTime).TotalMilliseconds < 1000.0 || (utcNow - _lastMapChangeTime).TotalMilliseconds < 2000.0)
					{
						continue;
					}
					if (rotationAbility.ToggleStatePropertyDid != 0)
					{
						IEntity entity = _currentEntity;
						if (entity != null)
						{
							uint num = rotationAbility.ToggleStatePropertyDid;
							if (num == 268484148)
							{
								num = 268442925u;
							}
							IProperty property = entity.GetProperty(num);
							if (property != null && rotationAbility.ToggleExpectedValue != null && string.Equals(Convert.ToString(property.Value), rotationAbility.ToggleExpectedValue, StringComparison.OrdinalIgnoreCase))
							{
								continue;
							}
						}
						if (IsToggleActive(value, rotationAbility.Name, rotationAbility.EffectDids))
						{
							continue;
						}
					}
					if (_sessionToggleFired.Contains(value))
					{
						continue;
					}
					IHotbarSlot hotbarSlot = null;
					if (rotationAbility.CachedHotbarIndex >= 0)
					{
						if (array == null)
						{
							array = _gameDataProvider?.GetHotbarMap();
						}
						if (array != null && rotationAbility.CachedHotbarIndex < array.Length)
						{
							IHotbarSlot hotbarSlot2 = array[rotationAbility.CachedHotbarIndex];
							if (hotbarSlot2 != null && hotbarSlot2.ReferenceDid == value)
							{
								hotbarSlot = hotbarSlot2;
							}
						}
					}
					if (hotbarSlot == null)
					{
						if (array == null)
						{
							array = _gameDataProvider?.GetHotbarMap();
						}
						if (array != null)
						{
							for (int j = 0; j < array.Length; j++)
							{
								IHotbarSlot hotbarSlot3 = array[j];
								if (hotbarSlot3 != null && hotbarSlot3.ReferenceDid == value)
								{
									hotbarSlot = hotbarSlot3;
									rotationAbility.CachedHotbarIndex = j;
									break;
								}
							}
						}
					}
					if (hotbarSlot != null)
					{
						rotationAbility.InvokeBar = hotbarSlot.Bar;
						rotationAbility.InvokeSlot = hotbarSlot.Slot;
						if (FireAbility(rotationAbility, skipCooldown: true))
						{
							rotationAbility.LastFired = utcNow;
							_lastHotbarUsageTime = utcNow;
							_sessionToggleFired.Add(value);
							Log($"TOGGLE [{i}] [{rotationAbility.KeyLabel}] {rotationAbility.Name} — fired");
						}
					}
				}
			}
			if (IsInSafeArea())
			{
				_pendingBuffTargetId = null;
				_pendingBuffAbility = null;
				_pendingBuffRevertId = null;
				return;
			}
			// A buff can be switched off while its cast is pending.
			if (_pendingBuffAbility != null && !_pendingBuffAbility.Autocast)
			{
				if (_pendingBuffRevertId.HasValue)
				{
					PluginSelect(_pendingBuffRevertId.Value);
				}
				_pendingBuffTargetId = null;
				_pendingBuffAbility = null;
				_pendingBuffRevertId = null;
			}
			if (_pendingBuffAbility != null)
			{
				if (_pendingBuffTargetId.HasValue)
				{
					ulong? num2 = _gameDataProvider?.GetCurrentCharacterId();
					bool flag = _pendingBuffTargetId == num2;
					bool flag2 = false;
					if (flag)
					{
						IEntity entity2 = _currentEntity;
						flag2 = IsEntityDead(entity2);
					}
					else
					{
						IReadOnlyList<IPartyMember> readOnlyList = _gameDataProvider?.GetPartyMembers();
						if (readOnlyList != null)
						{
							foreach (IPartyMember item in readOnlyList)
							{
								if (item.Id == _pendingBuffTargetId.Value)
								{
									flag2 = !item.IsValid() || !item.Connected() || item.HitPoints <= 0;
									break;
								}
							}
						}
					}
					if (!flag2)
					{
						uint valueOrDefault = _pendingBuffAbility.ReferenceDid.GetValueOrDefault();
						bool flag3 = false;
						if (flag)
						{
							if (_pendingBuffAbility.ToggleStatePropertyDid != 0)
							{
								IEntity entity3 = _currentEntity;
								if (entity3 != null)
								{
									IProperty property2 = entity3.GetProperty(_pendingBuffAbility.ToggleStatePropertyDid);
									flag3 = property2 != null && string.Equals(Convert.ToString(property2.Value), _pendingBuffAbility.ToggleExpectedValue, StringComparison.OrdinalIgnoreCase);
								}
							}
							if (!flag3 && valueOrDefault != 0 && BuffManager != null)
							{
								flag3 = BuffManager.IsEffectActive(valueOrDefault, _pendingBuffAbility.Name, _pendingBuffAbility.EffectDids);
							}
						}
						else if (_pendingBuffAbility.ToggleStatePropertyDid != 0)
						{
							IEntity entity4 = _selectedObject;
							if (entity4 != null)
							{
								IProperty property3 = entity4.GetProperty(_pendingBuffAbility.ToggleStatePropertyDid);
								flag3 = property3 != null && string.Equals(Convert.ToString(property3.Value), _pendingBuffAbility.ToggleExpectedValue, StringComparison.OrdinalIgnoreCase);
							}
						}
						if (flag3)
						{
							if (!flag)
							{
								string key = PartyBuffKey(valueOrDefault, _pendingBuffTargetId.Value, _pendingBuffAbility.Name);
								SetPartyBuffTime(key, utcNow);
								RecordBuffSuccess("party|" + key, utcNow);
							}
						}
						else if (FireAbility(_pendingBuffAbility, skipCooldown: true, _pendingBuffTargetId, requireInvoke: true))
						{
							_pendingBuffAbility.LastFired = utcNow;
							_lastBuffFireTime = utcNow;
							if (!flag)
							{
								string key2 = PartyBuffKey(valueOrDefault, _pendingBuffTargetId.Value, _pendingBuffAbility.Name);
								SetPartyBuffTime(key2, utcNow);
							}
							RecordBuffSuccess(flag ? ("self|" + _pendingBuffAbility.Name) : ("party|" + PartyBuffKey(valueOrDefault, _pendingBuffTargetId.Value, _pendingBuffAbility.Name)), utcNow);
							BuffLog("BUFF FIRE [" + _pendingBuffAbility.Name + "] on " + ((_pendingBuffTargetId == num2) ? "self" : "party member") + " id=" + _pendingBuffTargetId);
						}
						else
						{
							_lastBuffFireTime = utcNow;
							if (!flag)
							{
								RemovePartyBuffTime(PartyBuffKey(valueOrDefault, _pendingBuffTargetId.Value, _pendingBuffAbility.Name));
							}
							RecordBuffFailure(flag ? ("self|" + _pendingBuffAbility.Name) : ("party|" + PartyBuffKey(valueOrDefault, _pendingBuffTargetId.Value, _pendingBuffAbility.Name)), utcNow, BuffLog);
						}
					}
				}
				if (_pendingBuffRevertId.HasValue)
				{
					PluginSelect(_pendingBuffRevertId.Value);
				}
				_pendingBuffTargetId = null;
				_pendingBuffAbility = null;
				_pendingBuffRevertId = null;
			}
			if (_pendingEmergencyTargetId.HasValue && _pendingEmergencyAbility != null)
			{
				RotationAbility emergencyAbility = _pendingEmergencyAbility;
				ulong emergencyTargetId = _pendingEmergencyTargetId.Value;
				ulong? emergencyRevertId = _pendingTargetRevertId;
				try
				{
					// InvokeHotbar/InvokeAction take the target as an argument, so no
					// selection swap is needed. Only the legacy input-simulation path
					// requires the target to be selected.
					bool needsSelection = !EnsureInvokeSlot(emergencyAbility) && !(emergencyAbility.ReferenceDid.HasValue && emergencyAbility.ReferenceDid.Value != 0);
					if (needsSelection)
					{
						ulong? currentSelection = _gameDataProvider?.GetSelectedObjectId();
						if (!currentSelection.HasValue || currentSelection.Value != emergencyTargetId)
						{
							PluginSelect(emergencyTargetId);
							emergencyRevertId = currentSelection;
						}
					}
					if (FireAbility(emergencyAbility, skipCooldown: true, emergencyTargetId, requireInvoke: !needsSelection))
					{
						emergencyAbility.LastFired = utcNow;
						_lastEmergencyHealTargetId = emergencyTargetId;
						_lastEmergencyHealFireUtc = utcNow;
						Log($"EMERGENCY HEAL [{emergencyAbility.Name}] on {emergencyTargetId}" + (needsSelection ? " (via input simulation)" : " (no target swap)"));
						if (needsSelection && emergencyRevertId.HasValue && emergencyRevertId.Value != emergencyTargetId)
						{
							_pendingTargetRevertId = emergencyRevertId;
							_pendingTargetRevertTime = utcNow;
						}
						else
						{
							_pendingTargetRevertId = null;
						}
						_pendingEmergencyTargetId = null;
						_pendingEmergencyAbility = null;
					}
					else
					{
						if (needsSelection && emergencyRevertId.HasValue)
						{
							PluginSelect(emergencyRevertId.Value);
						}
						Log($"EMERGENCY HEAL [{emergencyAbility.Name}] not ready/refused - target left unchanged");
						_pendingEmergencyTargetId = null;
						_pendingEmergencyAbility = null;
						_pendingTargetRevertId = null;
					}
				}
				catch (Exception ex)
				{
					Log("EMERGENCY FIRE ERROR: " + ex.Message);
					if (emergencyRevertId.HasValue)
					{
						try { PluginSelect(emergencyRevertId.Value); } catch { }
					}
					_pendingEmergencyTargetId = null;
					_pendingEmergencyAbility = null;
					_pendingTargetRevertId = null;
				}
			}
			else if (_pendingTargetRevertId.HasValue && (utcNow - _pendingTargetRevertTime).TotalMilliseconds >= 700.0)
			{
				PluginSelect(_pendingTargetRevertId.Value);
				Log("EMERGENCY HEAL reverted target");
				_pendingTargetRevertId = null;
			}
			if (Emergency.Count > 0 && !_pendingEmergencyTargetId.HasValue)
			{
				bool _skipMounted = _config.SkipWhileMounted && (_currentEntity?.GetProperty(3872u) != null);
				if (_skipMounted)
				{
					Log("EMERGENCY SKIP: mounted");
					goto IL_SkipEmergency;
				}
				if ((utcNow - _lastEmergencyLogTime).TotalSeconds >= 1.0)
				{
					_lastEmergencyLogTime = utcNow;
					Log($"EMERGENCY CHECK: {Emergency.Count} abilities, not pending");
				}
				try
				{
					IEntity entity5 = _currentEntity;
					if (entity5 != null)
					{
						int? hitPoints_Current = entity5.HitPoints_Current;
						int? hitPoints_Max = entity5.HitPoints_Max;
						if (hitPoints_Current.HasValue && hitPoints_Max.HasValue && hitPoints_Max.Value > 0 && hitPoints_Current.Value > 0)
						{
							double num3 = (double)hitPoints_Current.Value / (double)hitPoints_Max.Value * 100.0;
							for (int num4 = 0; num4 < Emergency.Count; num4++)
							{
								RotationAbility rotationAbility2 = Emergency[num4];
								int selfHpThreshold = (rotationAbility2.SelfHpThreshold > 0) ? rotationAbility2.SelfHpThreshold : ((rotationAbility2.CooldownMs > 0) ? (int)rotationAbility2.CooldownMs : 0);
								if ((utcNow - _lastEmergencyLogTime).TotalSeconds >= 1.0)
								{
									Log($"EMERGENCY SELF CHECK [{num4}] {rotationAbility2.Name}: auto={rotationAbility2.Autocast} ref={rotationAbility2.ReferenceDid} scope={rotationAbility2.HealScope} hp%={num3:F0} threshold={selfHpThreshold}");
								}
								if (rotationAbility2.Autocast && rotationAbility2.ReferenceDid.HasValue && rotationAbility2.ReferenceDid != 0 && (!(rotationAbility2.HealScope != "Self") || !(rotationAbility2.HealScope != "Both")) && IsEmergencyHealReady(rotationAbility2, utcNow) && selfHpThreshold > 0 && !(num3 > (double)selfHpThreshold))
								{
									ulong? num6 = _gameDataProvider?.GetCurrentCharacterId();
									if (num6.HasValue)
									{
										_pendingEmergencyTargetId = num6;
										_pendingEmergencyAbility = rotationAbility2;
										_pendingTargetRevertId = null;
										Log($"EMERGENCY SELF [{num4}] HP={hitPoints_Current}/{hitPoints_Max} ({num3:F0}%) casting at self without changing target - will fire next tick");
										goto IL_1bed;
									}
								}
							}
						}
					}
				}
				catch (Exception ex)
				{
					Log("Emergency check error: " + ex.Message);
				}
				if (_config.EmergencyPartyHeal && Emergency.Count > 0 && !_pendingEmergencyTargetId.HasValue)
				{
					try
					{
						IReadOnlyList<IPartyMember> readOnlyList2 = _gameDataProvider?.GetPartyMembers();
						if (readOnlyList2 != null && readOnlyList2.Count > 0)
						{
							bool verbose = (utcNow - _lastPartyHealScanLogTime).TotalSeconds >= 5.0;
							if (verbose)
							{
								_lastPartyHealScanLogTime = utcNow;
								Log($"PARTY HEAL: {readOnlyList2.Count} party members found");
							}
							int[] array2 = new int[Emergency.Count];
							for (int k = 0; k < Emergency.Count; k++)
							{
								RotationAbility rotationAbility3 = Emergency[k];
								if (rotationAbility3.PartyHpThreshold <= 0)
								{
									continue;
								}
								int num7 = 0;
								foreach (IPartyMember item3 in readOnlyList2)
								{
									if (item3.IsValid() && item3.Connected() && item3.MaxHitPoints > 0 && item3.HitPoints > 0)
									{
										double val = (double)item3.HitPoints / (double)item3.MaxHitPoints * 100.0;
										double num8 = Math.Min(val, 100.0);
										if (num8 <= (double)rotationAbility3.PartyHpThreshold)
										{
											num7++;
										}
									}
								}
								array2[k] = num7;
								if (verbose)
								{
									Log($"PARTY COUNT [{k}] {rotationAbility3.Name}: {num7} below {rotationAbility3.PartyHpThreshold}% (need {rotationAbility3.PartyCountThreshold})");
								}
							}
							Vector3? myPos = GetWorldPosition(_currentEntity?.Location, _currentEntity?.Position);
							Dictionary<string, ulong> partyEntityIds = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
							try
							{
								foreach (IEntity e in GetEntitiesSnapshot())
								{
									if (e != null && !string.IsNullOrEmpty(e.Name))
										partyEntityIds[e.Name] = e.InstanceId;
								}
							}
							catch { }
						foreach (IPartyMember item4 in readOnlyList2)
							{
								if (!item4.IsValid() || !item4.Connected() || item4.Id == 0UL)
								{
									if (verbose)
										Log($"PARTY MEMBER [{item4?.Name}] skipped: invalid/not connected");
									continue;
								}
								// Hydrated member entity gives live HP, temp HP and location.
								// Fall back to the party roster values when it is not found.
								IEntity entById = null;
								try
								{
									entById = _gameDataProvider?.GetEntityAsync(item4.Id).ConfigureAwait(false).GetAwaiter().GetResult();
									if (entById != null && entById.IsDeleted)
									{
										entById = null;
									}
									if (entById != null)
									{
										DateTime lastRefresh;
										if (!_memberEntityRefreshUtc.TryGetValue(item4.Id, out lastRefresh) || (utcNow - lastRefresh).TotalMilliseconds >= 500.0)
										{
											_memberEntityRefreshUtc[item4.Id] = utcNow;
											try { entById.UpdateAsync().ConfigureAwait(false).GetAwaiter().GetResult(); }
											catch { }
										}
									}
								}
								catch { }
								ulong instId = item4.Id;
								int rosterHp = item4.HitPoints;
								int rosterMaxHp = item4.MaxHitPoints;
								int entityHp = entById?.HitPoints_Current ?? rosterHp;
								int entityMaxHp = entById?.HitPoints_Max ?? rosterMaxHp;
								// The party roster HP is noisy (current above max, jumps),
								// so trust the refreshed member entity when it has HP values.
								double rosterPct = ((rosterMaxHp > 0) ? ((double)rosterHp / (double)rosterMaxHp) : 1.0);
								double entityPct = ((entityMaxHp > 0) ? ((double)entityHp / (double)entityMaxHp) : 1.0);
								bool useEntityHp = entById != null && entityMaxHp > 0 && entityHp > 0;
								int partyHp = useEntityHp ? entityHp : rosterHp;
								int partyMaxHp = useEntityHp ? entityMaxHp : rosterMaxHp;
								int partyTempHp = Math.Max(0, entById?.HitPoints_Temp ?? 0);
								Vector3? entPos = GetWorldPosition(entById?.Location, entById?.Position);
								Vector3? rosterPos = GetWorldPosition(item4.Location, null);
								if (partyMaxHp <= 0 || partyHp <= 0)
								{
									if (verbose)
										Log($"PARTY MEMBER [{item4.Name}] skipped: dead/invalid hp ({partyHp}/{partyMaxHp})");
									continue;
								}
								if (verbose)
								{
									Log($"PARTY MEMBER [{item4.Name}] hp={partyHp}+{partyTempHp}tmp/{partyMaxHp} (entity={entityHp}/{entityMaxHp} roster={rosterHp}/{rosterMaxHp}) id={item4.Id} entity={(entById != null ? entById.InstanceId.ToString() : "none")}");
								}
								if (_config.HealRange > 0.0 && myPos.HasValue)
								{
									double entDist = (entPos.HasValue ? Math.Sqrt(Math.Pow(myPos.Value.X - entPos.Value.X, 2.0) + Math.Pow(myPos.Value.Y - entPos.Value.Y, 2.0)) : double.MaxValue);
									double rosterDist = (rosterPos.HasValue ? Math.Sqrt(Math.Pow(myPos.Value.X - rosterPos.Value.X, 2.0) + Math.Pow(myPos.Value.Y - rosterPos.Value.Y, 2.0)) : double.MaxValue);
									double dist = Math.Min(entDist, rosterDist);
									if (verbose)
									{
										Log($"PARTY MEMBER [{item4.Name}] dist={dist:F1}u (entity={((entDist == double.MaxValue) ? "?" : entDist.ToString("F1"))}u roster={((rosterDist == double.MaxValue) ? "?" : rosterDist.ToString("F1"))}u) range={_config.HealRange:F1}u");
									}
									if (dist > _config.HealRange)
									{
										if (verbose)
											Log($"PARTY MEMBER [{item4.Name}] out of range: {dist:F1}u > {_config.HealRange:F1}u");
										continue;
									}
								}
								DateTime healPausedUntil;
								if (_partyHealBlockedUntil.TryGetValue(instId, out healPausedUntil))
								{
									if (healPausedUntil > utcNow)
									{
										if (verbose)
											Log($"PARTY MEMBER [{item4.Name}] heal paused — game refused the last heal, waiting");
										continue;
									}
									_partyHealBlockedUntil.Remove(instId);
								}
								double num9 = (double)(partyHp + partyTempHp) / (double)partyMaxHp * 100.0;
								double num10 = Math.Min(num9, 100.0);
								for (int num11 = 0; num11 < Emergency.Count; num11++)
								{
									RotationAbility rotationAbility4 = Emergency[num11];
									if (rotationAbility4.Autocast && rotationAbility4.ReferenceDid.HasValue && rotationAbility4.ReferenceDid != 0 && (!(rotationAbility4.HealScope != "Party") || !(rotationAbility4.HealScope != "Both")) && rotationAbility4.PartyHpThreshold > 0 && IsEmergencyHealReady(rotationAbility4, utcNow) && !(num10 > (double)rotationAbility4.PartyHpThreshold) && (rotationAbility4.PartyCountThreshold <= 0 || array2[num11] >= rotationAbility4.PartyCountThreshold))
									{
									_pendingEmergencyTargetId = instId;
									_pendingEmergencyAbility = rotationAbility4;
									_pendingTargetRevertId = null;
									Log($"EMERGENCY PARTY targeting {item4.Name} HP={partyHp}+{partyTempHp}tmp/{partyMaxHp} ({num9:F1}% raw->{num10:F0}%) without changing target - will fire next tick targetId={instId}");
										goto IL_1bed;
									}
								}
							}
						}
						else if ((utcNow - _lastPartyHealScanLogTime).TotalSeconds >= 5.0)
						{
							_lastPartyHealScanLogTime = utcNow;
							Log("PARTY HEAL: no party members found");
						}
					}
					catch (Exception ex2)
					{
						Log("Party heal check error: " + ex2.Message);
					}
				}
			}
			IL_SkipEmergency:;
			if ((_config.AutoTargetFurthestEnemy || _config.AutoTargetClosestEnemy) && (utcNow - _lastAutoTargetCheck).TotalMilliseconds >= 500.0)
			{
				_lastAutoTargetCheck = utcNow;
				if (_config.AutoTargetFurthestEnemy)
				{
					AutoTargetFurthestEnemy();
				}
				else if (_config.AutoTargetClosestEnemy)
				{
					AutoTargetClosestEnemy();
				}
			}
			// Measuring what a monster actually publishes must not depend on
			// auto-targeting being switched on. The dump has its own throttle.
			DumpEntityProperties(_currentEntity, _entities);
			DumpNearbyDoors(_currentEntity, _entities);
			ulong selectedNowId = _gameDataProvider?.GetSelectedObjectId() ?? 0UL;
			if (selectedNowId != _lastSeenSelectionId)
			{
				_lastSeenSelectionId = selectedNowId;
				// A change of selection that the plugin did not make is a manual
				// click by the player. Keep it and run the full rotation. Casting
				// with a target argument can make the game select that target, so
				// ignore a selection that echoes the last cast target.
				bool castEcho = selectedNowId != 0UL && selectedNowId == _lastAttackTargetId && (utcNow - _lastAttackTargetUtc).TotalSeconds <= 2.0;
				if ((utcNow - _pluginSelectUtc).TotalSeconds > 2.0 && !castEcho)
				{
					_manualTargetId = selectedNowId;
					if (selectedNowId != 0UL)
					{
						Log($"MANUAL TARGET [{_selectedObject?.Name ?? FindEntityById(selectedNowId)?.Name ?? "?"}] id={selectedNowId} — full rotation, no target gates");
					}
				}
			}
			bool manualSelected = selectedNowId != 0UL && selectedNowId == _manualTargetId;
			bool rotationNeedsLos = RotationNeedsLineOfSight();
			bool selectedBehindWall = !manualSelected && rotationNeedsLos && IsSelectedTargetBehindWall();
			if (!manualSelected && !rotationNeedsLos && selectedNowId != 0UL && _selectedObject != null && IsCountedEnemy(_selectedObject) && (utcNow - _lastBlockedTargetLogUtc).TotalSeconds >= 2.0 && IsSelectedTargetBehindWall())
			{
				_lastBlockedTargetLogUtc = utcNow;
				Log($"LOS SKIP [{_selectedObject.Name}] — wall on map check, but no rotation ability needs line of sight (game flag)");
			}
			bool selectedHeld = !manualSelected && (selectedBehindWall || IsTargetBlocked(selectedNowId));
			_lastSelectedBlocked = selectedHeld;
			if (ActiveRotation.Count > 0 && selectedHeld)
			{
				if ((utcNow - _lastBlockedTargetLogUtc).TotalSeconds >= 2.0)
				{
					_lastBlockedTargetLogUtc = utcNow;
					if (selectedBehindWall)
					{
						string mapDetail = "";
						try
						{
							Vector3? spd = _currentEntity != null ? GetEntityWorldPosition(_currentEntity) : null;
							Vector3? tpd = _selectedObject != null ? GetEntityWorldPosition(_selectedObject) : null;
							if (spd.HasValue && tpd.HasValue)
							{
								mapDetail = $" self=({spd.Value.X:F1},{spd.Value.Y:F1},{spd.Value.Z:F1}) tgt=({tpd.Value.X:F1},{tpd.Value.Y:F1},{tpd.Value.Z:F1}) rule={_lastSelectedBlockWhy}";
							}
						}
						catch
						{
						}
						Log($"TARGET BLOCKED [{_selectedObject?.Name ?? "?"}] — wall or door on map check, holding rotation{mapDetail}");
					}
					else
					{
						Log($"TARGET BLOCKED [{_selectedObject?.Name ?? "?"}] — holding rotation (cast refused by door/wall/range)");
					}
				}
				// Auto-target owns the selection: clear a hostile target that
				// sits behind a wall or door so the game does not keep it
				// selected and the rotation is not stuck on it.
				if (selectedNowId != 0UL && _selectedObject != null && IsCountedEnemy(_selectedObject) && (_config.AutoTargetFurthestEnemy || _config.AutoTargetClosestEnemy) && (utcNow - _lastDeselectUtc).TotalSeconds >= 1.0)
				{
					_lastDeselectUtc = utcNow;
					try
					{
						PluginSelect(0UL);
						Log($"DESELECT [{_selectedObject?.Name ?? "?"}] — behind wall/door, selection cleared");
					}
					catch
					{
					}
				}
			}
			else if (ActiveRotation.Count > 0)
			{
				bool flag4 = _config?.AutocastRotationOnTarget ?? false;
				if (_config.MeleeRangeEnabled && _logCount++ % 10 == 0)
				{
					double? distanceToTarget = GetDistanceToTarget();
					if (distanceToTarget.HasValue)
					{
						Log($"MELEE DISTANCE: {distanceToTarget.Value:F1}u to target");
					}
				}
				List<RotationAbility> list = new List<RotationAbility>();
				for (int l = 0; l < ActiveRotation.Count; l++)
				{
					RotationAbility rotationAbility5 = ActiveRotation[l];
					if (!rotationAbility5.Autocast || !rotationAbility5.ReferenceDid.HasValue || rotationAbility5.ReferenceDid == 0 || (utcNow - rotationAbility5.LastFired).TotalMilliseconds < 150.0)
					{
						continue;
					}
					if (flag4)
					{
						IDdoGameDataProvider gameDataProvider = _gameDataProvider;
						if (gameDataProvider != null && !IsHostileOrBreakable(gameDataProvider))
						{
							if ((utcNow - _lastNoTargetLogTime).TotalSeconds >= 2.0)
							{
								_lastNoTargetLogTime = utcNow;
								Log($"NO HOSTILE TARGET - rotation held (selected={_selectedObject?.Name ?? "none"})");
							}
							// "Autocast rotation on target" means exactly that: while it
							// is switched on nothing fires without a hostile target
							// selected. It only looked like the option was ignored
							// because auto-target could not acquire a target and the
							// clock-drift bug blocked casting; both are fixed.
							continue;
						}
					}
					// Breakables and quest items are not rotation targets.
					if (_gameDataProvider != null && _selectedObject != null && !IsHostileOrBreakable(_gameDataProvider))
					{
						if ((utcNow - _lastNonCombatHoldLogTime).TotalSeconds >= 2.0)
						{
							_lastNonCombatHoldLogTime = utcNow;
							uint? heldWt = _selectedObject.WeeniePropertyCollection?.GetEnumProperty(287u)?.UInt32Value;
							Log($"ROTATION HELD [{_selectedObject.Name ?? "?"}] is not an enemy (weenie=0x{heldWt.GetValueOrDefault():X}) — autocast skipped");
						}
						continue;
					}
					// Per-ability champion filter. Skipped entirely when the
					// ability is left on "Any", so untouched abilities behave
					// exactly as before and cost nothing extra.
					string champFilter = rotationAbility5.ChampionFilter;
					if (!string.IsNullOrEmpty(champFilter) && champFilter != "Any")
					{
						bool targetIsChampion = IsChampion(_selectedObject);
						if (!ChampionFilterAllows(rotationAbility5, targetIsChampion))
						{
							if ((utcNow - _lastChampionFilterLogTime).TotalSeconds >= 2.0)
							{
								_lastChampionFilterLogTime = utcNow;
								Log($"CHAMPION FILTER: holding [{rotationAbility5.KeyLabel}] {rotationAbility5.Name} ({champFilter}, target={_selectedObject?.Name ?? "none"}, champion={targetIsChampion})");
							}
							continue;
						}
					}
					if (rotationAbility5.MinNearbyEnemies > 0)
					{
						int num13 = CountNearbyEnemies();
						int numCluster = CountClusteredEnemies();
						if (numCluster < rotationAbility5.MinNearbyEnemies)
						{
							if ((utcNow - _lastNearbyLogTime).TotalSeconds >= 1.0)
							{
								_lastNearbyLogTime = utcNow;
								Log($"MIN NEARBY [{l}] [{rotationAbility5.KeyLabel}] {rotationAbility5.Name} — nearby={num13} clustered={numCluster} need={rotationAbility5.MinNearbyEnemies} — {DescribeNearbyCensus()}");
							}
							continue;
						}
						if ((utcNow - _lastNearbyOkLogTime).TotalSeconds >= 2.0)
						{
							_lastNearbyOkLogTime = utcNow;
							Log($"MIN NEARBY OK [{l}] [{rotationAbility5.KeyLabel}] {rotationAbility5.Name} — nearby={num13} clustered={numCluster} need={rotationAbility5.MinNearbyEnemies} — {DescribeNearbyCensus()}");
						}
					}
					if (rotationAbility5.TargetHpThreshold > 0)
					{
						IEntity entity6 = _selectedObject;
						if (entity6 != null && IsHostileEntity(entity6) && entity6.HitPoints_Max.HasValue && entity6.HitPoints_Max > 0 && entity6.HitPoints_Current.HasValue)
						{
							int num14 = (int)((double)entity6.HitPoints_Current.Value / (double)entity6.HitPoints_Max.Value * 100.0);
							if (num14 > rotationAbility5.TargetHpThreshold)
							{
								if ((utcNow - _lastTargetHpLogTime).TotalSeconds >= 2.0)
								{
									_lastTargetHpLogTime = utcNow;
									Log($"TARGET HP [{l}] [{rotationAbility5.KeyLabel}] {rotationAbility5.Name} - target HP={num14}% threshold={rotationAbility5.TargetHpThreshold}%");
								}
								continue;
							}
						}
					}
					if (rotationAbility5.MinSpThreshold > 0)
					{
						IEntity entity7 = _currentEntity;
						if (entity7 != null && entity7.SpellPoints_Max.HasValue && entity7.SpellPoints_Max > 0 && entity7.SpellPoints_Current.HasValue)
						{
							int num15 = (int)((double)entity7.SpellPoints_Current.Value / (double)entity7.SpellPoints_Max.Value * 100.0);
							if (num15 < rotationAbility5.MinSpThreshold)
							{
								Log($"LOW SP [{l}] [{rotationAbility5.KeyLabel}] {rotationAbility5.Name} — SP={num15}% need={rotationAbility5.MinSpThreshold}%");
								continue;
							}
						}
					}
					if (IsOutOfAbilityGameRange(rotationAbility5, out double gameRangeDist, out double gameRange))
					{
						if ((utcNow - _lastGameRangeLogUtc).TotalSeconds >= 2.0)
						{
							_lastGameRangeLogUtc = utcNow;
							Log($"GAME RANGE [{l}] [{rotationAbility5.KeyLabel}] {rotationAbility5.Name} — dist={gameRangeDist:F1}u > game range {gameRange:F1}u");
						}
						continue;
					}
					double distance;
					if (!MeetsConditions(rotationAbility5))
					{
						Log($"CONDITION FAIL [{l}] [{rotationAbility5.KeyLabel}] {rotationAbility5.Name} — required buff/debuff not met");
					}
					else if (_config.MeleeRangeEnabled && !IsInMeleeRange(out distance))
					{
						Log($"MELEE OUT OF RANGE [{l}] [{rotationAbility5.KeyLabel}] {rotationAbility5.Name} dist={distance:F1}");
					}
					else if (!IsOnCooldownForAutocast(rotationAbility5))
					{
						// Only abilities that are actually ready go into the fire
						// list. The fire loop below stops at the first success,
						// so an ability that was still on cooldown used to be
						// re-pressed every ~150ms tick and starved everything
						// listed after it.
						list.Add(rotationAbility5);
					}
				}
				// Fire the ability that has been waiting the longest, not simply
				// the one nearest the top of the list. Otherwise the top entry
				// wins every tick and everything below it can sit unused for
				// seconds even though it is available.
				// AoE priority: an ability with a "Near" box above 0 only gets
				// this far when enough enemies are near it, so fire those first.
				// Otherwise use the waited-longest order.
				RotationAbility rotationAbility6 = null;
				list.Sort(delegate(RotationAbility a, RotationAbility b)
				{
					bool aNear = a.MinNearbyEnemies > 0;
					bool bNear = b.MinNearbyEnemies > 0;
					if (aNear != bNear)
					{
						return aNear ? -1 : 1;
					}
					return a.LastFired.CompareTo(b.LastFired);
				});
				foreach (RotationAbility candidate in list)
				{
					if (FireAbility(candidate, skipCooldown: true))
					{
						rotationAbility6 = candidate;
						break;
					}
				}
				if (rotationAbility6 != null)
				{
					rotationAbility6.LastFired = DateTime.UtcNow;
					_lastRotationFireUtc = DateTime.UtcNow;
					double pressBaseline;
					_pendingPressBaseRemaining = TryReadAbilityRemaining(rotationAbility6, out pressBaseline) ? pressBaseline : 0.0;
					_pendingPressAbility = rotationAbility6;
					_pendingPressUtc = DateTime.UtcNow;
					_pendingPressTargetId = _gameDataProvider?.GetSelectedObjectId() ?? 0UL;
					_pendingPressTargetName = _selectedObject?.Name ?? "";
					_outcomeTargetId = _pendingPressTargetId;
					_outcomeTargetName = _pendingPressTargetName;
					_outcomeAtUtc = DateTime.UtcNow;
					_outcomeSeq = ReadSelfInt(ActionCurrentDid) ?? -1;
					_outcomeSettled = false;
					Log("AUTOCAST [" + rotationAbility6.KeyLabel + "] " + rotationAbility6.Name);
				}
			}
			goto IL_1bed;
			IL_1bd5:
			BuffManager?.MaintenanceTick();
			return;
			IL_1bed:
			if (BuffOrder.Count > 0)
			{
				PrefillUsesPerRest();
				PrefillBuffEffectDids();
				if (_config.BuffDisablePublic)
				{
					bool flag5 = true;
					try
					{
						bool? flag6 = _gameDataProvider?.InTownAsync().GetAwaiter().GetResult();
						bool? flag7 = flag6;
						int num16;
						if (!flag7.HasValue)
						{
							IDdoGameDataProvider gameDataProvider2 = _gameDataProvider;
							if (gameDataProvider2 != null)
							{
								IEntity currentCharacter = _currentEntity;
								if (currentCharacter != null)
								{
									ILocation location = currentCharacter.Location;
									if (location != null && location.Indoors)
									{
										num16 = 0;
										goto IL_1cb6;
									}
								}
							}
							num16 = 1;
							goto IL_1cb6;
						}
						int num17 = ((flag7 == true) ? 1 : 0);
						goto IL_1cab;
						IL_1cab:
						flag5 = (byte)num17 != 0;
						goto end_IL_1c1e;
						IL_1cb6:
						num17 = num16;
						goto IL_1cab;
						end_IL_1c1e:;
					}
					catch
					{
					}
					if (flag5)
					{
						goto IL_1bd5;
					}
				}
				if (_config.BuffDisableWilderness)
				{
					try
					{
						bool? wInTown = _gameDataProvider?.InTownAsync().GetAwaiter().GetResult();
						if ((!wInTown.HasValue || !wInTown.Value) && _gameDataProvider?.GetInstanceQuestDidAsync().GetAwaiter().GetResult().GetValueOrDefault() == 0)
						{
							IEntity wChar = _currentEntity;
							if (wChar != null && wChar.Location != null && !wChar.Location.Indoors)
							{
								BuffLog("BUFF SKIP: wilderness area");
								goto IL_1bd5;
							}
						}
					}
					catch { }
				}
				if ((utcNow - _lastBuffFireTime).TotalMilliseconds >= 1500.0)
				{
					for (int m = 0; m < BuffOrder.Count; m++)
					{
						int num18 = (_autoBuffIndex + m) % BuffOrder.Count;
						RotationAbility rotationAbility7 = BuffOrder[num18];
						// Active is the on/off switch for a buff. BuffOnMissing only
						// picks the mode, so a buff with Active off never casts.
						if (!rotationAbility7.Autocast || !rotationAbility7.ReferenceDid.HasValue || rotationAbility7.ReferenceDid == 0)
						{
							continue;
						}
						string buffScope = rotationAbility7.BuffScope ?? "Self";
						bool wantSelf = buffScope != "Party";
						bool wantParty = buffScope != "Self";
						bool selfMissing = false;
						if (wantSelf)
						{
							bool flag9 = false;
							if (rotationAbility7.ToggleStatePropertyDid != 0)
							{
								IEntity entity8 = _currentEntity;
								if (entity8 != null)
								{
									IProperty property4 = entity8.GetProperty(rotationAbility7.ToggleStatePropertyDid);
									flag9 = property4 != null && string.Equals(Convert.ToString(property4.Value), rotationAbility7.ToggleExpectedValue, StringComparison.OrdinalIgnoreCase);
								}
							}
							if (!flag9)
							{
								flag9 = IsToggleActive(rotationAbility7.ReferenceDid.Value, rotationAbility7.Name, rotationAbility7.EffectDids);
							}
							// Shows what the effect check sees for this buff (every 5s).
							{
								string buffKey = rotationAbility7.Name ?? "";
								DateTime lastStateLog;
								if (!_buffStateLogUtc.TryGetValue(buffKey, out lastStateLog) || (utcNow - lastStateLog).TotalSeconds >= 5.0)
								{
									_buffStateLogUtc[buffKey] = utcNow;
									BuffRemaining stateRem = BuffManager?.GetEffectRemaining(rotationAbility7.ReferenceDid.Value, 0u, rotationAbility7.Name, rotationAbility7.EffectDids);
									string stateRemText = "";
									if (stateRem != null && stateRem.IsActive && stateRem.RemainingSeconds != int.MaxValue)
									{
										stateRemText = $" ({stateRem.RemainingSeconds}s left)";
									}
									BuffLog($"BUFF STATE [{buffKey}]: {(flag9 ? "on character" : "missing")}{stateRemText}");
								}
							}
							if (rotationAbility7.BuffOnMissing)
							{
								if (!flag9)
								{
									DateTime lastBuffCast;
									if (!_buffLoopCastUtc.TryGetValue(rotationAbility7.Name ?? "", out lastBuffCast) || (utcNow - lastBuffCast).TotalMilliseconds >= 5000.0)
									{
										// The effect is gone from the character: cast again right away.
										// Only wait 5s so a cast in flight can show up as an effect first.
										selfMissing = true;
									}
								}
							}
							else
							{
								long num19 = (long)rotationAbility7.DurationMinutes * 60000L + (long)rotationAbility7.DurationSeconds * 1000L;
								if (num19 <= 0)
								{
									TryLearnBuffDuration(rotationAbility7);
									num19 = (long)rotationAbility7.DurationMinutes * 60000L + (long)rotationAbility7.DurationSeconds * 1000L;
								}
								if (num19 <= 0)
								{
									long tableMs = LookupBuffDurationFromTable(rotationAbility7.Name);
									if (tableMs > 0)
									{
										SetBuffDuration(rotationAbility7, (float)tableMs / 1000f);
										num19 = tableMs;
									}
								}
								if (num19 <= 0)
								{
									// Same fallback as the party path: 300 s when nothing is known.
									num19 = 300000L;
								}
								if (rotationAbility7.LastFired == DateTime.MinValue || (utcNow - rotationAbility7.LastFired).TotalMilliseconds >= (double)num19)
								{
									selfMissing = true;
								}
							}
						}
						if (selfMissing && IsBuffRetryBlocked("self|" + (rotationAbility7.Name ?? ""), utcNow))
						{
							selfMissing = false;
						}
						if (!selfMissing)
						{
							if (wantParty && !IsOnCooldown(rotationAbility7) && !_pendingBuffTargetId.HasValue)
							{
								ulong? partyTarget = FindPartyMemberNeedingBuff(rotationAbility7, utcNow);
								if (partyTarget.HasValue)
								{
									_pendingBuffTargetId = partyTarget;
									_pendingBuffAbility = rotationAbility7;
									_pendingBuffRevertId = null;
									break;
								}
							}
							continue;
						}
						if (IsOnCooldown(rotationAbility7))
						{
							continue;
						}
						if (rotationAbility7.RequiresTarget)
						{
							ulong? num21 = _gameDataProvider?.GetCurrentCharacterId();
							IEntity entity9 = _currentEntity;
							if (IsEntityDead(entity9))
							{
								BuffLog("SKIP BUFF [" + rotationAbility7.Name + "] — self is dead");
								continue;
							}
							if (num21.HasValue)
							{
								_pendingBuffTargetId = num21;
								_pendingBuffAbility = rotationAbility7;
								_pendingBuffRevertId = null;
								BuffLog($"BUFF TARGET [{rotationAbility7.Name}] -> self — will fire next tick (no target swap)");
								break;
							}
							BuffLog("SKIP BUFF [" + rotationAbility7.Name + "] — no valid target");
						}
						else if (FireAbility(rotationAbility7, skipCooldown: true))
						{
							_autoBuffIndex = (num18 + 1) % BuffOrder.Count;
							rotationAbility7.LastFired = utcNow;
							_lastBuffFireTime = utcNow;
							_buffLoopCastUtc[rotationAbility7.Name ?? ""] = utcNow;
							RecordBuffSuccess("self|" + (rotationAbility7.Name ?? ""), utcNow);
							long num24 = (long)rotationAbility7.DurationMinutes * 60000L + (long)rotationAbility7.DurationSeconds * 1000L;
							BuffLog($"AUTOCAST [Buff] [{rotationAbility7.KeyLabel}] {rotationAbility7.Name} ({(rotationAbility7.BuffOnMissing ? "on-missing" : ("every " + ((num24 > 0) ? $"{num24 / 1000}s" : "?")))}, {buffScope})");
							if (!rotationAbility7.BuffOnMissing && num24 <= 0)
							{
								TryLearnBuffDuration(rotationAbility7);
							}
							break;
						}
						else
						{
							_lastBuffFireTime = utcNow;
							RecordBuffFailure("self|" + (rotationAbility7.Name ?? ""), utcNow, BuffLog);
						}
					}
				}
			}
			goto IL_1bd5;
		}
		catch (Exception ex3)
		{
			Log("Autocast error: " + ex3.Message);
		}
		finally
		{
			Interlocked.Exchange(ref _autocastTickRunning, 0);
			_lastSuccessfulTick = DateTime.UtcNow;
		}
	}

	private static string StripAndLower(string s)
	{
		return new string(s.Where((char c) => char.IsLetterOrDigit(c)).ToArray()).ToLowerInvariant();
	}

	private void RefreshAbilityCommands()
	{
		try
		{
			IHotbarSlot[] array = _gameDataProvider?.GetHotbarMap();
			if (array == null || array.Length == 0)
			{
				return;
			}
			lock (_lock)
			{
				IPropertyMaster propertyMaster = _gameDataProvider?.PropertyMaster;
				IGameDataProvider gameDataProvider = _gameDataProvider;
				IHotbarSlot[] array2 = array;
				IHotbarSlot[] array3 = array2;
				IHotbarSlot[] array4 = array3;
				foreach (IHotbarSlot hotbarSlot in array4)
				{
					if (hotbarSlot == null)
					{
						continue;
					}
					uint referenceDid = hotbarSlot.ReferenceDid;
					if (referenceDid == 0)
					{
						continue;
					}
					uint? inputAction = hotbarSlot.GetInputAction();
					if (!inputAction.HasValue || inputAction.Value == 0)
					{
						continue;
					}
					if (!_didNameCache.ContainsKey(referenceDid) && propertyMaster != null)
					{
						string value = LookupNameFromDid(referenceDid, propertyMaster, gameDataProvider);
						if (!string.IsNullOrEmpty(value))
						{
							_didNameCache[referenceDid] = value;
						}
					}
					if (_didNameCache.TryGetValue(referenceDid, out var value2))
					{
						_nameCmdMap[value2] = inputAction.Value;
						string text = StripAndLower(value2);
						if (text != value2)
						{
							_nameCmdMap[text] = inputAction.Value;
						}
					}
					foreach (RotationAbility item in Rotation)
					{
						if (item.ReferenceDid == referenceDid)
						{
							item.CommandValue = inputAction.Value;
						}
					}
					foreach (RotationAbility nukeItem in NukeRotation)
					{
						if (nukeItem.ReferenceDid == referenceDid)
						{
							nukeItem.CommandValue = inputAction.Value;
						}
					}
					foreach (RotationAbility item2 in BuffOrder)
					{
						if (item2.ReferenceDid == referenceDid)
						{
							item2.CommandValue = inputAction.Value;
						}
					}
					foreach (RotationAbility toggleBuff in ToggleBuffs)
					{
						if (toggleBuff.ReferenceDid == referenceDid)
						{
							toggleBuff.CommandValue = inputAction.Value;
						}
					}
				}
				if (BuffManager == null)
				{
					return;
				}
				IHotbarSlot[] array5 = array;
				IHotbarSlot[] array6 = array5;
				IHotbarSlot[] array7 = array6;
				foreach (IHotbarSlot hotbarSlot2 in array7)
				{
					if (hotbarSlot2 == null)
					{
						continue;
					}
					uint referenceDid2 = hotbarSlot2.ReferenceDid;
					if (referenceDid2 == 0)
					{
						continue;
					}
					uint? inputAction2 = hotbarSlot2.GetInputAction();
					if (!inputAction2.HasValue || inputAction2.Value == 0)
					{
						continue;
					}
					foreach (ToggledStanceConfig toggledStance in BuffManager.Profile.ToggledStances)
					{
						if (toggledStance.ActionDid == referenceDid2)
						{
							toggledStance.CommandValue = inputAction2.Value;
						}
					}
				}
			}
		}
		catch
		{
		}
	}

	private bool IsInSafeArea()
	{
		try
		{
			IDdoGameDataProvider gameDataProvider = _gameDataProvider;
			if (gameDataProvider == null)
			{
				return false;
			}
			if (_progressActive || _inPortalSpace)
			{
				return true;
			}
			bool? flag = gameDataProvider.InTownAsync().GetAwaiter().GetResult();
			if (flag.HasValue && flag.Value)
			{
				return true;
			}
		}
		catch
		{
		}
		return false;
	}

	internal double? GetDistanceToTarget()
	{
		try
		{
			IEntity entity = _currentEntity;
			if (entity == null)
			{
				return null;
			}
			IEntity entity2 = _selectedObject;
			if (entity2 == null)
			{
				return null;
			}
			Vector3? vector = entity.Location?.Position;
			Vector3? vector2 = entity2.Location?.Position;
			if (!vector.HasValue || !vector2.HasValue)
			{
				return null;
			}
			Vector3 value = vector.Value;
			Vector3 value2 = vector2.Value;
			double num = value.X - value2.X;
			double num2 = value.Y - value2.Y;
			return Math.Sqrt(num * num + num2 * num2);
		}
		catch
		{
			return null;
		}
	}

	internal bool IsInMeleeRange(out double distance)
	{
		double? distanceToTarget = GetDistanceToTarget();
		if (!distanceToTarget.HasValue)
		{
			distance = -1.0;
			return false;
		}
		distance = distanceToTarget.Value;
		return distance <= 1.5;
	}

	internal bool IsInMeleeRange()
	{
		double distance;
		return IsInMeleeRange(out distance);
	}

	// Sticky targeting. Once a hostile is selected, keep it until it is really
	// gone: dead, deleted, no longer an enemy, or further away than the search
	// range. The game exposes no line of sight information, so switching away
	// from a fight that is already running only ever costs casts. This is a
	// switching rule only - it never claims to know about walls.
	private bool KeepCurrentTarget(IEntity self, Vector3 selfPos, double maxRange, string label)
	{
		try
		{
			ulong? selectedId = _gameDataProvider?.GetSelectedObjectId();
			if (selectedId.HasValue && selectedId.Value != 0L)
			{
				IEntity current = null;
				IEntity tracked = _selectedObject;
				if (tracked != null && tracked.InstanceId == selectedId.Value)
				{
					current = tracked;
				}
				else
				{
					IReadOnlyCollection<IEntity> source = _entities;
					if (source != null)
					{
						foreach (IEntity item in source)
						{
							if (item != null && item.InstanceId == selectedId.Value)
							{
								current = item;
								break;
							}
						}
					}
				}
				if (current != null && current.InstanceId != 0L && (self == null || current.InstanceId != self.InstanceId) && IsCountedEnemy(current) && !IsVisibilityRejected(current) && !IsTargetBlocked(current.InstanceId) && !IsLosBlocked(current, self))
				{
					bool dead = IsEntityDead(current);
					if (!dead)
					{
						Vector3? currentPos = GetEntityWorldPosition(current);
						if (currentPos.HasValue && !IsHeightRejected(selfPos, currentPos.Value))
						{
							double distance2 = Distance(selfPos, currentPos.Value);
							if (!(maxRange > 0.0) || !(distance2 > maxRange))
							{
								// Improved Precise Shot: switch when another target has
								// more enemies lined up behind it.
								if (_config != null && _config.ImprovedPreciseShot && HasBetterIpsTarget(self, selfPos, current, maxRange))
								{
									if ((DateTime.UtcNow - _lastAutoTargetDiagLogTime).TotalSeconds >= 2.0)
									{
										_lastAutoTargetDiagLogTime = DateTime.UtcNow;
										Log($"AUTOTARGET [{label}] switch: '{current.Name}' dist={distance2:F1} dropped, a better line-up target is usable");
									}
									return false;
								}
								// Keep the current target, unless champion preference is on
								// and a higher priority class (reaper, champion, caster)
								// is usable right now.
								if (_config != null && _config.PreferChampionTargets && HasBetterPriorityTarget(self, selfPos, current, maxRange))
								{
									if ((DateTime.UtcNow - _lastAutoTargetDiagLogTime).TotalSeconds >= 2.0)
									{
										_lastAutoTargetDiagLogTime = DateTime.UtcNow;
										Log($"AUTOTARGET [{label}] switch: '{current.Name}' dist={distance2:F1} dropped, a higher priority target is usable");
									}
									return false;
								}
								if ((DateTime.UtcNow - _lastAutoTargetDiagLogTime).TotalSeconds >= 2.0)
								{
									_lastAutoTargetDiagLogTime = DateTime.UtcNow;
									Log($"AUTOTARGET [{label}] keep: '{current.Name}' id={current.InstanceId} dist={distance2:F1} still usable, not switching");
								}
								return true;
							}
						}
					}
				}
			}
		}
		catch
		{
		}
		return false;
	}

	// Improved Precise Shot: how far a body may be from the straight line
	// from you to the target and still be hit by the shot on its way through.
	private const float IpsLineHalfWidth = 1.75f;
	// Only targets within this angle of where the character faces count.
	private const float IpsFacingHalfAngleDegrees = 30f;
	private DateTime _lastIpsLineLogUtc = DateTime.MinValue;

	private static double? ComputeTargetHeading(Vector3 selfPos, Vector3 targetPos)
	{
		// Compass heading: North = 0, East = 90, South = 180, West = 270.
		double dx = targetPos.X - selfPos.X;
		double dy = targetPos.Y - selfPos.Y;
		if (dx * dx + dy * dy < 0.01)
		{
			return null;
		}
		double heading = Math.Atan2(dx, dy) * (180.0 / Math.PI);
		if (heading < 0.0)
		{
			heading += 360.0;
		}
		return heading;
	}

	// True when the character faces the target within the IPS facing arc.
	// If the game does not report the character heading, do not block.
	private bool IsFacingTarget(Vector3 selfPos, Vector3 targetPos)
	{
		try
		{
			double? selfHeading = _currentEntity?.Heading;
			double? targetHeading = ComputeTargetHeading(selfPos, targetPos);
			if (!selfHeading.HasValue || !targetHeading.HasValue)
			{
				return true;
			}
			double diff = Math.Abs(selfHeading.Value - targetHeading.Value);
			if (diff > 180.0)
			{
				diff = 360.0 - diff;
			}
			return diff <= IpsFacingHalfAngleDegrees;
		}
		catch
		{
			return true;
		}
	}

	// Counts bodies the shot can pass through before it stops on the target:
	// the target itself (1) plus every other candidate close to the straight
	// line from your chest to the target's chest, in front of it.
	// `extra` holds hidden foes: they are not picked as targets, but Improved
	// Precise Shot passes through them and knocks them out of stealth.
	private static int CountIpsHits(Vector3 selfPos, Vector3 targetPos, ulong targetId, List<(IEntity Entity, Vector3 Pos, double Dist)> candidates, List<(IEntity Entity, Vector3 Pos, double Dist)> extra)
	{
		int hits = 1;
		float dx = targetPos.X - selfPos.X;
		float dy = targetPos.Y - selfPos.Y;
		if (dx * dx + dy * dy < 0.04f)
		{
			return hits;
		}
		Vector3 lineStart = new Vector3(selfPos.X, selfPos.Y, selfPos.Z + 1.2f);
		Vector3 lineEnd = new Vector3(targetPos.X, targetPos.Y, targetPos.Z + 1.1f);
		hits += CountIpsLine(lineStart, lineEnd, targetId, candidates);
		hits += CountIpsLine(lineStart, lineEnd, targetId, extra);
		return hits;
	}

	private static int CountIpsLine(Vector3 lineStart, Vector3 lineEnd, ulong targetId, List<(IEntity Entity, Vector3 Pos, double Dist)> bodies)
	{
		int count = 0;
		if (bodies == null)
		{
			return 0;
		}
		float lx = lineEnd.X - lineStart.X;
		float ly = lineEnd.Y - lineStart.Y;
		float lz = lineEnd.Z - lineStart.Z;
		float len2 = lx * lx + ly * ly + lz * lz;
		if (len2 < 0.04f)
		{
			return 0;
		}
		foreach (var o in bodies)
		{
			if (o.Entity == null || o.Entity.InstanceId == targetId)
			{
				continue;
			}
			float px = o.Pos.X - lineStart.X;
			float py = o.Pos.Y - lineStart.Y;
			float pz = o.Pos.Z + 1.0f - lineStart.Z;
			float t = (px * lx + py * ly + pz * lz) / len2;
			if (t <= 0.02f || t >= 0.98f)
			{
				continue;
			}
			float cx = px - lx * t;
			float cy = py - ly * t;
			float cz = pz - lz * t;
			float off = MathF.Sqrt(cx * cx + cy * cy + cz * cz);
			if (off > IpsLineHalfWidth)
			{
				continue;
			}
			count++;
		}
		return count;
	}

	// Hidden foes that are still loaded and not behind a wall. They count as
	// bodies in an Improved Precise Shot line (the shot knocks them out of
	// stealth) but are never picked as the target.
	private List<(IEntity Entity, Vector3 Pos, double Dist)> CollectHiddenBodies(IEntity self, Vector3 selfPos)
	{
		List<(IEntity, Vector3, double)> list = new List<(IEntity, Vector3, double)>();
		try
		{
			IReadOnlyCollection<IEntity> ents = _entities;
			if (ents == null)
			{
				return list;
			}
			foreach (IEntity item in ents)
			{
				if (item == null || item.InstanceId == 0UL || item.IsDeleted || (self != null && item.InstanceId == self.InstanceId))
				{
					continue;
				}
				if (!IsHiddenCondition(item) || !IsHostileEntity(item, true))
				{
					continue;
				}
				if (item.HitPoints_Current.HasValue && item.HitPoints_Current.Value <= 0)
				{
					continue;
				}
				if (IsTargetBlocked(item.InstanceId))
				{
					continue;
				}
				Vector3? pos = GetEntityWorldPosition(item);
				if (!pos.HasValue)
				{
					continue;
				}
				if (IsLosBlocked(item, self))
				{
					continue;
				}
				list.Add((item, pos.Value, Distance(selfPos, pos.Value)));
			}
		}
		catch
		{
		}
		return list;
	}

	// Picks the candidate with the most bodies in the line. Ties fall back to
	// champion/caster preference, then to the furthest (or closest) target.
	private void SelectBestIpsTarget(List<(IEntity Entity, Vector3 Pos, double Dist)> list, Vector3 selfPos, bool preferByType, bool closest, ref IEntity entity2, ref double num2, List<(IEntity Entity, Vector3 Pos, double Dist)> extra)
	{
		if (list == null || list.Count == 0)
		{
			return;
		}
		IEntity pick = null;
		double pickDist = 0.0;
		Vector3 pickPos = default(Vector3);
		int pickHits = -1;
		int facingRejected = 0;
		double? selfHeading = null;
		try
		{
			selfHeading = _currentEntity?.Heading;
		}
		catch
		{
		}
		foreach (var c in list)
		{
			if (!IsFacingTarget(selfPos, c.Pos))
			{
				facingRejected++;
				continue;
			}
			int hits = CountIpsHits(selfPos, c.Pos, c.Entity.InstanceId, list, extra);
			bool better = pick == null || hits > pickHits || (hits == pickHits && (preferByType ? IsBetterTarget(c.Entity, c.Dist, pick, pickDist, !closest) : (closest ? c.Dist < pickDist : c.Dist > pickDist)));
			if (better)
			{
				pick = c.Entity;
				pickDist = c.Dist;
				pickPos = c.Pos;
				pickHits = hits;
			}
		}
		if (pick != null)
		{
			entity2 = pick;
			num2 = pickDist;
			if ((DateTime.UtcNow - _lastIpsLineLogUtc).TotalSeconds >= 2.0)
			{
				_lastIpsLineLogUtc = DateTime.UtcNow;
				double? tgtHeading = ComputeTargetHeading(selfPos, pickPos);
				double diff = (selfHeading.HasValue && tgtHeading.HasValue) ? Math.Abs(selfHeading.Value - tgtHeading.Value) : -1.0;
				if (diff > 180.0)
				{
					diff = 360.0 - diff;
				}
				Log($"IPS LINE: pick='{pick.Name}' hits={pickHits} dist={pickDist:F1} selfHeading={(selfHeading.HasValue ? selfHeading.Value.ToString("F0") : "?")} targetHeading={(tgtHeading.HasValue ? tgtHeading.Value.ToString("F0") : "?")} diff={diff:F0} facingRejected={facingRejected} candidates={list.Count} halfAngle={IpsFacingHalfAngleDegrees:F0}");
			}
		}
		else if (facingRejected > 0 && (DateTime.UtcNow - _lastIpsLineLogUtc).TotalSeconds >= 2.0)
		{
			_lastIpsLineLogUtc = DateTime.UtcNow;
			Log($"IPS LINE: none faced, facingRejected={facingRejected} candidates={list.Count} selfHeading={(selfHeading.HasValue ? selfHeading.Value.ToString("F0") : "?")} halfAngle={IpsFacingHalfAngleDegrees:F0}");
		}
	}

	// True when another usable enemy has more bodies lined up behind it than
	// the current target does.
	private bool HasBetterIpsTarget(IEntity self, Vector3 selfPos, IEntity current, double maxRange)
	{
		try
		{
			Vector3? curPos = GetEntityWorldPosition(current);
			if (!curPos.HasValue)
			{
				return false;
			}
			IReadOnlyCollection<IEntity> list = _entities;
			if (list == null || list.Count == 0)
			{
				return false;
			}
			List<(IEntity Entity, Vector3 Pos, double Dist)> usable = new List<(IEntity, Vector3, double)>();
			foreach (IEntity item in list)
			{
				if (item == null || item.InstanceId == 0UL || (self != null && item.InstanceId == self.InstanceId))
				{
					continue;
				}
				if (!IsCountedEnemy(item) || IsVisibilityRejected(item) || IsTargetBlocked(item.InstanceId))
				{
					continue;
				}
				if (item.HitPoints_Current.HasValue && item.HitPoints_Current.Value <= 0)
				{
					continue;
				}
				Vector3? pos = GetEntityWorldPosition(item);
				if (!pos.HasValue)
				{
					continue;
				}
				if (IsHeightRejected(selfPos, pos.Value))
				{
					continue;
				}
				double dist = Distance(selfPos, pos.Value);
				if (maxRange > 0.0 && dist > maxRange)
				{
					continue;
				}
				usable.Add((item, pos.Value, dist));
			}
			List<(IEntity Entity, Vector3 Pos, double Dist)> hiddenBodies = CollectHiddenBodies(self, selfPos);
			int curHits = IsFacingTarget(selfPos, curPos.Value) ? CountIpsHits(selfPos, curPos.Value, current.InstanceId, usable, hiddenBodies) : 0;
			foreach (var c in usable)
			{
				if (c.Entity.InstanceId == current.InstanceId)
				{
					continue;
				}
				if (IsLosBlocked(c.Entity, self) || !IsFacingTarget(selfPos, c.Pos))
				{
					continue;
				}
				if (CountIpsHits(selfPos, c.Pos, c.Entity.InstanceId, usable, hiddenBodies) > curHits)
				{
					return true;
				}
			}
			return false;
		}
		catch
		{
			return false;
		}
	}

	// True when another usable enemy has a better priority tier than the
	// current target (same rules as the scan: reaper, champion, caster, rest).
	private bool HasBetterPriorityTarget(IEntity self, Vector3 selfPos, IEntity current, double maxRange)
	{
		try
		{
			int currentTier = TargetPriorityTier(current);
			if (currentTier == 0)
			{
				return false;
			}
			IReadOnlyCollection<IEntity> list = _entities;
			if (list == null || list.Count == 0)
			{
				return false;
			}
			foreach (IEntity item in list)
			{
				if (item == null || item.InstanceId == 0UL || item.InstanceId == current.InstanceId || (self != null && item.InstanceId == self.InstanceId))
				{
					continue;
				}
				if (TargetPriorityTier(item) >= currentTier)
				{
					continue;
				}
				if (!IsCountedEnemy(item) || IsVisibilityRejected(item) || IsTargetBlocked(item.InstanceId))
				{
					continue;
				}
				if (item.HitPoints_Current.HasValue && item.HitPoints_Current.Value <= 0)
				{
					continue;
				}
				Vector3? pos = GetEntityWorldPosition(item);
				if (!pos.HasValue)
				{
					continue;
				}
				if (IsHeightRejected(selfPos, pos.Value))
				{
					continue;
				}
				if (maxRange > 0.0 && Distance(selfPos, pos.Value) > maxRange)
				{
					continue;
				}
				if (IsLosBlocked(item, self))
				{
					continue;
				}
				return true;
			}
		}
		catch
		{
		}
		return false;
	}

	internal void AutoTargetFurthestEnemy()
	{
		try
		{
			IEntity entity = _currentEntity;
			if (entity == null || !(entity.Location?.Position).HasValue)
			{
				if ((DateTime.UtcNow - _lastAutoTargetDiagLogTime).TotalSeconds >= 2.0)
				{
					_lastAutoTargetDiagLogTime = DateTime.UtcNow;
					Log($"AUTOTARGET [furthest] BAIL: _currentEntity={(entity == null ? "null" : "'" + entity.Name + "'")} hasPos={(entity != null && (entity.Location?.Position).HasValue)}");
				}
				return;
			}
			// Distances must use world positions: local positions are relative
			// to each landblock and cannot be compared across landblocks.
			Vector3 value = GetEntityWorldPosition(entity) ?? entity.Location.Position.Value;
			double num = _config.AutoTargetMaxRange;
			double num2 = -1.0;
			if (KeepCurrentTarget(entity, value, num, "furthest"))
			{
				return;
			}
			_atRejNotEnemy = 0;
			_atRejDead = 0;
			_atRejNoPos = 0;
			_atRejInvisible = 0;
			_atRejHeight = 0;
			_atRejBlocked = 0;
			_atRejLosGeo = 0;
			_atRejLosDoor = 0;
			_atRejLosUnknown = 0;
			IEntity entity2 = null;
			bool preferByType = _config != null && _config.PreferChampionTargets;
			double champNum = -1.0;
			IEntity champEntity = null;
			List<(IEntity Entity, Vector3 Pos, double Dist)> ipsList = (_config != null && _config.ImprovedPreciseShot) ? new List<(IEntity, Vector3, double)>() : null;
			IReadOnlyCollection<IEntity> readOnlyCollection = _entities;
			if (readOnlyCollection != null && readOnlyCollection.Count > 0)
			{
				foreach (IEntity item in readOnlyCollection)
				{
					if (item == null || item.InstanceId == 0L || item.InstanceId == entity.InstanceId || TargetIsRejected(item, entity))
					{
						continue;
					}
					Vector3? vector = GetEntityWorldPosition(item);
					if (vector.HasValue)
					{
						double num3 = Distance(value, vector.Value);
						if (ipsList != null && (!(num > 0.0) || !(num3 > num)))
						{
							ipsList.Add((item, vector.Value, num3));
						}
						if ((!(num > 0.0) || !(num3 > num)) && num3 > num2)
						{
							num2 = num3;
							entity2 = item;
						}
						if (preferByType && (!(num > 0.0) || !(num3 > num)) && IsBetterTarget(item, num3, champEntity, champNum, true))
						{
							champNum = num3;
							champEntity = item;
						}
					}
				}
			}
			if (preferByType && champEntity != null)
			{
				entity2 = champEntity;
				num2 = champNum;
			}
			if (ipsList != null && ipsList.Count > 0)
			{
				SelectBestIpsTarget(ipsList, value, preferByType, _config.AutoTargetClosestEnemy && !_config.AutoTargetFurthestEnemy, ref entity2, ref num2, CollectHiddenBodies(entity, value));
			}
			if (entity2 == null)
			{
				IEntity entity3 = _selectedObject;
				if (entity3 != null && entity3.InstanceId != entity.InstanceId && entity3.InstanceId != 0 && IsCountedEnemy(entity3) && !IsVisibilityRejected(entity3) && !IsTargetBlocked(entity3.InstanceId) && !IsLosBlocked(entity3, entity) && (!entity3.HitPoints_Current.HasValue || entity3.HitPoints_Current.Value > 0))
				{
					Vector3? vector2 = GetEntityWorldPosition(entity3);
					if (vector2.HasValue && !IsHeightRejected(value, vector2.Value))
					{
						double num4 = Distance(value, vector2.Value);
						if (num <= 0.0 || num4 <= num)
						{
							entity2 = entity3;
							num2 = num4;
						}
					}
				}
			}
			if (entity2 != null)
			{
				ulong? curSelId = _gameDataProvider?.GetSelectedObjectId();
				if (curSelId != entity2.InstanceId)
					PluginSelect(entity2.InstanceId);
			}
			if ((DateTime.UtcNow - _lastAutoTargetDiagLogTime).TotalSeconds >= 2.0)
			{
				_lastAutoTargetDiagLogTime = DateTime.UtcNow;
				Log($"AUTOTARGET [furthest] OK: scanned={((readOnlyCollection != null) ? readOnlyCollection.Count : 0)} picked={(entity2 == null ? "none" : "'" + entity2.Name + "' id=" + entity2.InstanceId + " dist=" + num2.ToString("F1"))} maxRange={num.ToString("F1")} rej: notEnemy={_atRejNotEnemy} dead={_atRejDead} noPos={_atRejNoPos} invisible={_atRejInvisible} height={_atRejHeight} blocked={_atRejBlocked} los={_atRejLosGeo}/{_atRejLosDoor}/{_atRejLosUnknown}{VisibilityCensusReportDetailed(entity, entity2, readOnlyCollection)}");
			}
		}
		catch
		{
		}
	}

	internal void AutoTargetClosestEnemy()
	{
		try
		{
			IEntity entity = _currentEntity;
			if (entity == null || !(entity.Location?.Position).HasValue)
			{
				if ((DateTime.UtcNow - _lastAutoTargetDiagLogTime).TotalSeconds >= 2.0)
				{
					_lastAutoTargetDiagLogTime = DateTime.UtcNow;
					Log($"AUTOTARGET [closest] BAIL: _currentEntity={(entity == null ? "null" : "'" + entity.Name + "'")} hasPos={(entity != null && (entity.Location?.Position).HasValue)}");
				}
				return;
			}
			Vector3 value = GetEntityWorldPosition(entity) ?? entity.Location.Position.Value;
			double num = _config.AutoTargetMaxRange;
			double num2 = double.MaxValue;
			if (KeepCurrentTarget(entity, value, num, "closest"))
			{
				return;
			}
			_atRejNotEnemy = 0;
			_atRejDead = 0;
			_atRejNoPos = 0;
			_atRejInvisible = 0;
			_atRejHeight = 0;
			_atRejBlocked = 0;
			_atRejLosGeo = 0;
			_atRejLosDoor = 0;
			_atRejLosUnknown = 0;
			IEntity entity2 = null;
			bool preferByType = _config != null && _config.PreferChampionTargets;
			double champNum = double.MaxValue;
			IEntity champEntity = null;
			List<(IEntity Entity, Vector3 Pos, double Dist)> ipsList = (_config != null && _config.ImprovedPreciseShot) ? new List<(IEntity, Vector3, double)>() : null;
			// Closest enemy the character faces, and closest faced champion.
			double facedNum = double.MaxValue;
			IEntity facedEntity = null;
			double facedChampNum = double.MaxValue;
			IEntity facedChampEntity = null;
			IReadOnlyCollection<IEntity> readOnlyCollection = _entities;
			if (readOnlyCollection != null && readOnlyCollection.Count > 0)
			{
				foreach (IEntity item in readOnlyCollection)
				{
					if (item == null || item.InstanceId == 0L || item.InstanceId == entity.InstanceId || TargetIsRejected(item, entity))
					{
						continue;
					}
					Vector3? vector = GetEntityWorldPosition(item);
					if (vector.HasValue)
					{
						double num3 = Distance(value, vector.Value);
						if (ipsList != null && (!(num > 0.0) || !(num3 > num)))
						{
							ipsList.Add((item, vector.Value, num3));
						}
						if ((!(num > 0.0) || !(num3 > num)) && num3 < num2)
						{
							num2 = num3;
							entity2 = item;
						}
						if (preferByType && (!(num > 0.0) || !(num3 > num)) && IsBetterTarget(item, num3, champEntity, champNum, false))
						{
							champNum = num3;
							champEntity = item;
						}
						if ((!(num > 0.0) || !(num3 > num)) && IsFacingTarget(value, vector.Value))
						{
							if (num3 < facedNum)
							{
								facedNum = num3;
								facedEntity = item;
							}
							if (preferByType && IsBetterTarget(item, num3, facedChampEntity, facedChampNum, false))
							{
								facedChampNum = num3;
								facedChampEntity = item;
							}
						}
					}
				}
			}
			if (preferByType && champEntity != null)
			{
				entity2 = champEntity;
				num2 = champNum;
			}
			// The game refuses attacks on a target outside the front arc
			// (game alert "Target out of heading"). Prefer the closest enemy the
			// character faces. Fall back to the closest enemy overall, so
			// auto-target does not go idle when every enemy is behind you.
			if (facedChampEntity != null)
			{
				entity2 = facedChampEntity;
				num2 = facedChampNum;
			}
			else if (facedEntity != null)
			{
				Vector3? curPos = (entity2 != null) ? GetEntityWorldPosition(entity2) : null;
				if (curPos == null || !IsFacingTarget(value, curPos.Value))
				{
					entity2 = facedEntity;
					num2 = facedNum;
				}
			}
			if (ipsList != null && ipsList.Count > 0)
			{
				SelectBestIpsTarget(ipsList, value, preferByType, _config.AutoTargetClosestEnemy && !_config.AutoTargetFurthestEnemy, ref entity2, ref num2, CollectHiddenBodies(entity, value));
			}
			if (entity2 == null)
			{
				IEntity entity3 = _selectedObject;
				if (entity3 != null && entity3.InstanceId != entity.InstanceId && entity3.InstanceId != 0 && IsCountedEnemy(entity3) && !IsVisibilityRejected(entity3) && !IsTargetBlocked(entity3.InstanceId) && !IsLosBlocked(entity3, entity) && (!entity3.HitPoints_Current.HasValue || entity3.HitPoints_Current.Value > 0))
				{
					Vector3? vector2 = GetEntityWorldPosition(entity3);
					if (vector2.HasValue && !IsHeightRejected(value, vector2.Value))
					{
						double num4 = Distance(value, vector2.Value);
						if (num <= 0.0 || num4 <= num)
						{
							entity2 = entity3;
							num2 = num4;
						}
					}
				}
			}
			if (entity2 != null)
			{
				ulong? curSelId = _gameDataProvider?.GetSelectedObjectId();
				if (curSelId != entity2.InstanceId)
					PluginSelect(entity2.InstanceId);
			}
			if ((DateTime.UtcNow - _lastAutoTargetDiagLogTime).TotalSeconds >= 2.0)
			{
				_lastAutoTargetDiagLogTime = DateTime.UtcNow;
				Log($"AUTOTARGET [closest] OK: scanned={((readOnlyCollection != null) ? readOnlyCollection.Count : 0)} picked={(entity2 == null ? "none" : "'" + entity2.Name + "' id=" + entity2.InstanceId + " dist=" + num2.ToString("F1"))} maxRange={num.ToString("F1")} rej: notEnemy={_atRejNotEnemy} dead={_atRejDead} noPos={_atRejNoPos} invisible={_atRejInvisible} height={_atRejHeight} blocked={_atRejBlocked} los={_atRejLosGeo}/{_atRejLosDoor}/{_atRejLosUnknown}{VisibilityCensusReportDetailed(entity, entity2, readOnlyCollection)}");
			}
		}
		catch
		{
		}
	}

	private static bool? ReadPropertyBool(IProperty property)
	{
		if (property?.Value == null)
		{
			return null;
		}
		try
		{
			if (property.Value is bool b)
			{
				return b;
			}
			if (property.Value is string s)
			{
				long? parsedBool = ParsePropertyString(s);
				if (parsedBool.HasValue)
				{
					return parsedBool.Value != 0L;
				}
				if (bool.TryParse(s.Trim(), out bool parsedFlag))
				{
					return parsedFlag;
				}
				return null;
			}
			if (property.Value is IConvertible)
			{
				return Convert.ToBoolean(property.Value);
			}
		}
		catch
		{
		}
		return null;
	}

	// Game property values can be plain text numbers or hex text such as
	// "0x01" (for example AI_WaitingForEntrance). Parse both forms.
	private static long? ParsePropertyString(string s)
	{
		if (string.IsNullOrWhiteSpace(s))
		{
			return null;
		}
		s = s.Trim();
		if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
		{
			return long.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hex) ? hex : (long?)null;
		}
		return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long number) ? number : (long?)null;
	}

	private static long? ReadPropertyLong(IProperty property)
	{
		if (property?.Value == null)
		{
			return null;
		}
		try
		{
			if (property.Value is string s)
			{
				return ParsePropertyString(s);
			}
			if (property.Value is bool b)
			{
				return b ? 1L : 0L;
			}
			if (property.Value is IConvertible)
			{
				return Convert.ToInt64(property.Value);
			}
		}
		catch
		{
		}
		return null;
	}

	/// <summary>
	/// Property id for DdoProperty.Monster_Champion_Type (0x1000AB08). Zero
	/// means an ordinary monster; anything else means a champion (the value
	/// also encodes the champion flavour).
	/// </summary>
	internal const uint ChampionTypePropertyDid = 268479240u;

	/// <summary>
	/// True when the entity is a champion. Unknown/absent property counts as
	/// "not a champion" so existing behaviour is preserved when the game does
	/// not expose the tag.
	/// </summary>
	private int TargetPriorityTier(IEntity entity)
	{
		if (entity == null) return 3;
		if (IsReaperEntity(entity)) return 0;
		if (IsChampion(entity)) return 1;
		if (IsCasterEntity(entity)) return 2;
		return 3;
	}

	private static bool NameHasAny(string name, string[] keys)
	{
		if (string.IsNullOrEmpty(name)) return false;
		for (int i = 0; i < keys.Length; i++)
		{
			if (name.IndexOf(keys[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
		}
		return false;
	}

	private bool IsReaperEntity(IEntity entity)
	{
		try
		{
			if (entity == null) return false;
			if (NameHasAny(entity.Name, ReaperNameKeys)) return true;
			return NameHasAny(entity.WeenieName, ReaperNameKeys);
		}
		catch { return false; }
	}

	private bool IsCasterEntity(IEntity entity)
	{
		try
		{
			if (entity == null) return false;
			if (NameHasAny(entity.Name, CasterNameKeys)) return true;
			return NameHasAny(entity.WeenieName, CasterNameKeys);
		}
		catch { return false; }
	}

	private bool IsBetterTarget(IEntity candidate, double candidateDistance, IEntity best, double bestDistance, bool furthest)
	{
		if (candidate == null) return false;
		if (best == null) return true;
		int candidateTier = TargetPriorityTier(candidate);
		int bestTier = TargetPriorityTier(best);
		if (candidateTier != bestTier) return candidateTier < bestTier;
		return furthest ? (candidateDistance > bestDistance) : (candidateDistance < bestDistance);
	}

	private static readonly string[] ReaperNameKeys = new string[] { "reaper" };

	private static readonly string[] CasterNameKeys = new string[]
	{
		"shaman", "wizard", "sorcer", "mage", "warlock", "witch", "priest", "cleric",
		"adept", "cultist", "necromancer", "conjurer", "summoner", "evoker", "illusionist",
		"enchanter", "diviner", "abjurer", "transmuter", "druid", "oracle", "prophet",
		"seer", "hexer", "archmage", "ritualist", "yuan-ti", "mind flayer", "beholder", "hag"
	};

		// Counters explaining why auto-target rejected creatures during the last
	// scan. Diagnostics only - they drive the throttled AUTOTARGET log line so
	// "picked=none" can be explained instead of guessed at.
	private int _atRejNotEnemy = 0;
	private int _atRejDead = 0;
	private int _atRejNoPos = 0;
	private int _atRejInvisible = 0;
	private int _atRejHeight = 0;
	private int _atRejBlocked = 0;
	private int _atRejLosGeo = 0;
	private int _atRejLosDoor = 0;
	private int _atRejLosUnknown = 0;
	private const uint ToggleStateDid = 0x100008B3u;
	private const uint ToggleInTransitionDid = 0x10001162u;
	private DateTime _lastLosLogUtc = DateTime.MinValue;
	private DateTime _lastLosClearLogUtc = DateTime.MinValue;
	private DateTime _lastDoorDiagUtc = DateTime.MinValue;
	private DateTime _cachedDoorScanUtc = DateTime.MinValue;
	private IReadOnlyList<IEntity> _cachedDoors;
	private DateTime _cachedOpenDoorUtc = DateTime.MinValue;
	private List<Vector3> _cachedOpenDoors;
	private string _lastSelectedBlockWhy = "";

	// Diagnostic only. Every creature carries its own "visibility to enemies"
	// flag. Nobody has documented what actually drives it, so it is measured
	// here instead of guessed at: the auto-target log line now reports the flag
	// of the creature it picked plus a count of the flags seen nearby.
	private static readonly uint EnemyTargetVisibilityDid = 268446388u;

	private int ReadEnemyVisibility(IEntity target)
	{
		try
		{
			if (target == null)
			{
				return -1;
			}
			long? raw = ReadPropertyLong(target.GetProperty(EnemyTargetVisibilityDid));
			if (!raw.HasValue)
			{
				return -1;
			}
			return (int)raw.Value;
		}
		catch
		{
			return -1;
		}
	}

	// Reject only creatures the game explicitly marks as not visible to enemies
	// (1 = invisible, 2 = concealed). Missing, 0 (not-set) and 3 (visible) pass.
	// The property semantics are undocumented, so unknown values are never rejected.
	private bool IsVisibilityRejected(IEntity entity)
	{
		int vis = ReadEnemyVisibility(entity);
		return vis == 1 || vis == 2;
	}

	// Targets on another floor or ledge are close in flat X/Y but far apart in
	// height. The log shows the real targets the player fights are 0u to 4.0u
	// higher or lower. Hidden mobs on the floor above, the floor below, or the
	// next ledge down are 5.8u (Ogre) to 17.6u (Night Brigade Wizard) away.
	// 4.5u sits in the gap.
	private const float MaxTargetHeightDifference = 4.5f;

	private static bool IsHeightRejected(Vector3 selfPos, Vector3 targetPos)
	{
		return MathF.Abs(selfPos.Z - targetPos.Z) > MaxTargetHeightDifference;
	}

	private static string VisibilityName(int value)
	{
		switch (value)
		{
		case 0:
			return "not-set";
		case 1:
			return "invisible";
		case 2:
			return "concealed";
		case 3:
			return "visible";
		default:
			return "unknown";
		}
	}

	// Diagnostic only. Other Dungeon Helper plugins decide "who is this creature
	// already fighting" from these AI properties. Every name below states its own
	// meaning, so nothing here is invented:
	//   AI_NPC_m_iidCurrentTarget - instance id of whoever this creature is
	//                               currently attacking
	//   AI_NPC_m_bIsInCombat      - 1 while this creature is in combat
	//   NPC_IsAttacking           - 1 while this creature is attacking
	//   AI_AttackState            - numeric AI attack state
	// Nothing is filtered on these yet. This line only reports what the game
	// actually returns, so the next change can be based on measured values.
	private static readonly uint AiCurrentTargetDid = 268451949u;
	private static readonly uint AiNpcIsInCombatDid = 268458597u;
	private static readonly uint NpcIsAttackingDid = 268437558u;
	private static readonly uint AiAttackStateDid = 268439566u;
	private DateTime _lastEngagementLogTime = DateTime.MinValue;

	private DateTime _lastPropertyDumpTime = DateTime.MinValue;

	private string DescribePropertyValue(IProperty property)
	{
		try
		{
			if (property == null)
			{
				return "null";
			}
			object value = property.Value;
			if (value == null)
			{
				return "null";
			}
			string text = value as string;
			if (text != null)
			{
				return "\"" + (text.Length > 60 ? text.Substring(0, 60) + "..." : text) + "\"";
			}
			if (value is IConvertible)
			{
				return Convert.ToString(value);
			}
			return "<" + value.GetType().Name + ">";
		}
		catch
		{
			return "?";
		}
	}

	private void DumpEntityProperties(IEntity self, IReadOnlyCollection<IEntity> source)
	{
		try
		{
			if ((DateTime.UtcNow - _lastPropertyDumpTime).TotalSeconds < 20.0)
			{
				return;
			}
			_lastPropertyDumpTime = DateTime.UtcNow;
			IEntity target = null;
			IEntity tracked = _selectedObject;
			if (tracked != null && tracked.InstanceId != 0L && IsCountedEnemy(tracked) && (self == null || tracked.InstanceId != self.InstanceId))
			{
				target = tracked;
			}
			if (target == null && source != null)
			{
				foreach (IEntity item in source)
				{
					if (item == null || item.InstanceId == 0L || (self != null && item.InstanceId == self.InstanceId))
					{
						continue;
					}
					if (!IsCountedEnemy(item))
					{
						continue;
					}
					target = item;
					break;
				}
			}
			if (target == null)
			{
				_lastPropertyDumpTime = DateTime.UtcNow.AddSeconds(-15.0);
				DumpNearbyDoors(self, source);
				return;
			}
			IPropertyCollection collection = target.GetCombinedPropertyCollection();
			if (collection == null)
			{
				return;
			}
			IReadOnlyList<IProperty> properties = collection.Properties;
			if (properties == null)
			{
				return;
			}
			ulong selfId = (self != null) ? self.InstanceId : 0L;
			string selfText = (selfId != 0L) ? selfId.ToString() : null;
			Log($"AUTOTARGET PROPDUMP '{target.Name}' id={target.InstanceId} count={properties.Count} selfId={selfId}");
			int dumped = 0;
			foreach (IProperty property in properties)
			{
				if (property == null)
				{
					continue;
				}
				if (dumped >= 400)
				{
					Log("  PROP ... truncated at 400");
					break;
				}
				dumped++;
				uint did = property.PropertyId;
				string name;
				try
				{
					name = _gameDataProvider?.PropertyMaster?.GetSafePropertyName(did);
				}
				catch
				{
					name = null;
				}
				string text = DescribePropertyValue(property);
				string flag = "";
				if (!string.IsNullOrEmpty(selfText) && text != null && text.Contains(selfText))
				{
					flag = " <<< SELF";
				}
				Log($"  PROP 0x{did:X8} {did} {name} = {text}{flag}");
			}
		}
		catch
		{
		}
	}

	// Diagnostic probe: logs door-like entities near the player (position and
	// properties) so a real door check can be built from measured data.
	private void DumpNearbyDoors(IEntity self, IReadOnlyCollection<IEntity> source)
	{
		try
		{
			if (source == null || self == null)
			{
				return;
			}
			if ((DateTime.UtcNow - _lastDoorDumpTime).TotalSeconds < 15.0)
			{
				return;
			}
			_lastDoorDumpTime = DateTime.UtcNow;
			Vector3? selfPos = GetWorldPosition(self.Location, self.Position);
			if (!selfPos.HasValue)
			{
				return;
			}
			foreach (IEntity item in source)
			{
				if (item == null || item.InstanceId == 0UL || item.IsDeleted || item.InstanceId == self.InstanceId)
				{
					continue;
				}
				bool isDoor = false;
				uint? wt = null;
				try
				{
					wt = item.WeeniePropertyCollection?.GetEnumProperty(287u)?.UInt32Value;
					if (wt.HasValue && (WeenieType)wt.Value == WeenieType.Door)
					{
						isDoor = true;
					}
				}
				catch
				{
				}
				if (!isDoor && !string.IsNullOrEmpty(item.Name) && item.Name.IndexOf("door", StringComparison.OrdinalIgnoreCase) >= 0)
				{
					isDoor = true;
				}
				if (!isDoor)
				{
					continue;
				}
				Vector3? pos = GetEntityWorldPosition(item);
				if (!pos.HasValue)
				{
					continue;
				}
				double dist = Distance(selfPos.Value, pos.Value);
				if (dist > 40.0)
				{
					continue;
				}
				DateTime last;
				if (_doorDumpTimes.TryGetValue(item.InstanceId, out last) && (DateTime.UtcNow - last).TotalSeconds < 60.0)
				{
					continue;
				}
				_doorDumpTimes[item.InstanceId] = DateTime.UtcNow;
				Log($"DOORDUMP '{item.Name}' id={item.InstanceId} type=0x{wt:X} dist={dist:F1} pos=({pos.Value.X:F1},{pos.Value.Y:F1},{pos.Value.Z:F1})");
				IPropertyCollection collection = item.GetCombinedPropertyCollection();
				if (collection?.Properties != null)
				{
					int dumped = 0;
					foreach (IProperty property in collection.Properties)
					{
						if (property == null)
						{
							continue;
						}
						if (dumped >= 120)
						{
							Log("  DOORPROP ... truncated at 120");
							break;
						}
						dumped++;
						uint did = property.PropertyId;
						string name = null;
						try { name = _gameDataProvider?.PropertyMaster?.GetSafePropertyName(did); } catch { }
						Log($"  DOORPROP 0x{did:X8} {did} {name} = {DescribePropertyValue(property)}");
					}
				}
			}
		}
		catch
		{
		}
	}

	private string DescribeEngagement(IEntity item)
	{
		try
		{
			if (item == null)
			{
				return "null";
			}
			long? num = ReadPropertyLong(item.GetProperty(AiCurrentTargetDid));
			long? num2 = ReadPropertyLong(item.GetProperty(AiNpcIsInCombatDid));
			long? num3 = ReadPropertyLong(item.GetProperty(NpcIsAttackingDid));
			long? num4 = ReadPropertyLong(item.GetProperty(AiAttackStateDid));
			return "c=" + (num.HasValue ? num.Value.ToString() : "?") + ",b=" + (num2.HasValue ? num2.Value.ToString() : "?") + ",a=" + (num3.HasValue ? num3.Value.ToString() : "?") + ",s=" + (num4.HasValue ? num4.Value.ToString() : "?");
		}
		catch
		{
			return "threw";
		}
	}

	// Reported on its own line so the visibility census line stays exactly as it
	// is. Counts how many nearby creatures say they are in combat / attacking and
	// what their current AI target is, plus the first few by name.
	private string EngagementCensusReport(IEntity self, IReadOnlyCollection<IEntity> source)
	{
		int num = 0;
		int num2 = 0;
		int num3 = 0;
		int num4 = 0;
		int num5 = 0;
		int num6 = 0;
		int num7 = 0;
		string text = string.Empty;
		try
		{
			IReadOnlyCollection<IEntity> readOnlyCollection = ((source != null) ? source : _entities);
			if (readOnlyCollection != null)
			{
				Vector3? vector = null;
				try
				{
					vector = (self != null) ? GetEntityWorldPosition(self) : null;
				}
				catch
				{
					vector = null;
				}
				double num8 = (_config != null) ? ((double)_config.AutoTargetMaxRange) : 0.0;
				foreach (IEntity item in readOnlyCollection)
				{
					try
					{
						if (item == null || item.InstanceId == 0L)
						{
							continue;
						}
						if (self != null && item.InstanceId == self.InstanceId)
						{
							continue;
						}
						if (!IsCountedEnemy(item))
						{
							continue;
						}
						Vector3? vector2 = GetEntityWorldPosition(item);
						if (!vector2.HasValue)
						{
							continue;
						}
						if (vector.HasValue && num8 > 0.0 && Distance(vector.Value, vector2.Value) > num8)
						{
							continue;
						}
						num4++;
						long? num9 = ReadPropertyLong(item.GetProperty(AiCurrentTargetDid));
						if (num9.HasValue && num9.Value != 0L)
						{
							if (self != null && (ulong)num9.Value == self.InstanceId)
							{
								num++;
							}
							else
							{
								num2++;
							}
						}
						else
						{
							num3++;
						}
						long? num10 = ReadPropertyLong(item.GetProperty(AiNpcIsInCombatDid));
						if (num10.HasValue && num10.Value != 0L)
						{
							num5++;
						}
						long? num11 = ReadPropertyLong(item.GetProperty(NpcIsAttackingDid));
						if (num11.HasValue && num11.Value != 0L)
						{
							num6++;
						}
						if (num4 <= 8)
						{
							text = text + ((text.Length == 0) ? " near: " : ", ") + item.Name + "(" + DescribeEngagement(item) + ")";
						}
					}
					catch
					{
						num7++;
					}
				}
			}
		}
		catch
		{
		}
		return ", examined=" + num4 + " onUs=" + num + " onOther=" + num2 + " none=" + num3 + " combat=" + num5 + " attacking=" + num6 + " threw=" + num7 + " selfId=" + ((self != null) ? self.InstanceId.ToString() : "?") + text;
	}

	// Rebuilt census. The first version always reported zeros, so instead of
	// guessing why, every step is now guarded on its own and the result says how
	// many creatures were actually looked at, plus the first few flags by name.
	// That way one bad creature can no longer wipe out the whole count.


	private static byte? ReadByteProperty(IProperty property)
	{
		if (property == null)
		{
			return null;
		}
		try
		{
			long? parsed = ReadPropertyLong(property);
			if (parsed.HasValue)
			{
				return (byte)(parsed.Value & 0xFF);
			}
		}
		catch
		{
		}
		return null;
	}

	private IReadOnlyList<IEntity> GetDoorEntities()
	{
		DateTime now = DateTime.UtcNow;
		if (_cachedDoors != null && (now - _cachedDoorScanUtc).TotalSeconds < 1.0)
		{
			return _cachedDoors;
		}
		List<IEntity> doors = new List<IEntity>();
		try
		{
			IReadOnlyList<IEntity> list = _entities;
			if (list != null)
			{
				foreach (IEntity item in list)
				{
					if (item == null || item.InstanceId == 0UL || item.IsDeleted)
					{
						continue;
					}
					try
					{
						uint? wt = item.WeeniePropertyCollection?.GetEnumProperty(287u)?.UInt32Value;
						if (wt.HasValue && ((WeenieType)wt.Value == WeenieType.Door || wt.Value == 0x00090081u))
						{
							doors.Add(item);
						}
					}
					catch
					{
					}
				}
			}
		}
		catch
		{
		}
		_cachedDoors = doors;
		_cachedDoorScanUtc = now;
		return doors;
	}

	// World positions of doors the game reports open (toggle state not 0).
	private List<Vector3> GetOpenDoorPositions()
	{
		DateTime now = DateTime.UtcNow;
		if (_cachedOpenDoors != null && (now - _cachedOpenDoorUtc).TotalSeconds < 0.5)
		{
			return _cachedOpenDoors;
		}
		List<Vector3> open = new List<Vector3>();
		try
		{
			IReadOnlyList<IEntity> doors = GetDoorEntities();
			if (doors != null)
			{
				foreach (IEntity door in doors)
				{
					try
					{
						byte? state = ReadByteProperty(door.GetProperty(ToggleStateDid));
						if (!state.HasValue || state.Value == 0)
						{
							continue;
						}
						Vector3? p = GetEntityWorldPosition(door);
						if (p.HasValue)
						{
							open.Add(p.Value);
						}
					}
					catch
					{
					}
				}
			}
		}
		catch
		{
		}
		_cachedOpenDoors = open;
		_cachedOpenDoorUtc = now;
		return open;
	}

	private bool DoorBlocksLine(IEntity self, IEntity target, Vector3 selfPos, Vector3 targetPos)
	{
		IReadOnlyList<IEntity> doors = GetDoorEntities();
		if (doors == null || doors.Count == 0)
		{
			return false;
		}
		Vector3 a = new Vector3(selfPos.X, selfPos.Y, selfPos.Z + 1.2f);
		Vector3 b = new Vector3(targetPos.X, targetPos.Y, targetPos.Z + 1.1f);
		float dx = b.X - a.X;
		float dy = b.Y - a.Y;
		float dz = b.Z - a.Z;
		float len2 = dx * dx + dy * dy;
		if (len2 < 0.25f)
		{
			return false;
		}
		bool blocked = false;
		foreach (IEntity door in doors)
		{
			try
			{
				Vector3? dp = GetEntityWorldPosition(door);
				if (!dp.HasValue)
				{
					continue;
				}
				float t = ((dp.Value.X - a.X) * dx + (dp.Value.Y - a.Y) * dy) / len2;
				if (t < 0.04f || t > 0.96f)
				{
					continue;
				}
				float px = a.X + dx * t;
				float py = a.Y + dy * t;
				float pz = a.Z + dz * t;
				float perp = MathF.Sqrt((dp.Value.X - px) * (dp.Value.X - px) + (dp.Value.Y - py) * (dp.Value.Y - py));
				if (perp > 1.4f)
				{
					continue;
				}
				if (MathF.Abs(dp.Value.Z + 1.0f - pz) > 3.5f)
				{
					continue;
				}
				byte? state = ReadByteProperty(door.GetProperty(ToggleStateDid));
				byte? trans = ReadByteProperty(door.GetProperty(ToggleInTransitionDid));
				bool open = state.HasValue && state.Value != 0;
				if ((DateTime.UtcNow - _lastDoorDiagUtc).TotalSeconds >= 3.0)
				{
					_lastDoorDiagUtc = DateTime.UtcNow;
					Vector3? local = door.Location?.Position;
					Log($"LOS DOOR '{door.Name}' id={door.InstanceId} t={t:F2} perp={perp:F1} dz={dp.Value.Z + 1f - pz:F1} state={(state.HasValue ? state.Value.ToString() : "null")} trans={(trans.HasValue ? trans.Value.ToString() : "null")} local=({local?.X:F1},{local?.Y:F1},{local?.Z:F1}) heading=({door.RawHeading?.X:F2},{door.RawHeading?.Y:F2},{door.RawHeading?.Z:F2},{door.RawHeading?.W:F2}) -> {(open ? "OPEN" : "CLOSED")}");
				}
				if (!open)
				{
					blocked = true;
				}
			}
			catch
			{
			}
		}
		return blocked;
	}

	private void LogLosBlocked(IEntity entity, Vector3 selfPos, Vector3 tgtPos, string what)
	{
		if ((DateTime.UtcNow - _lastLosLogUtc).TotalSeconds < 2.0)
		{
			return;
		}
		_lastLosLogUtc = DateTime.UtcNow;
		Log($"AUTOTARGET LOS: {what} blocks '{entity?.Name}' id={entity?.InstanceId ?? 0UL} self=({selfPos.X:F1},{selfPos.Y:F1},{selfPos.Z:F1}) tgt=({tgtPos.X:F1},{tgtPos.Y:F1},{tgtPos.Z:F1})");
	}

	// Wall/door check for the target the game currently has selected, without
	// touching auto-target counters or logs. Used to stop the rotation from
	// firing at a selected mob that stands behind a wall or door.
	// Game data property on an ability: it needs line of sight to the target
	// (Action_Action_m_bShouldPerformLOS, 0x10001D92). A missing property or a
	// read error counts as "needs LOS", which keeps the old behavior.
	private const uint PropAbilityNeedsLos = 268443026u;
	private const uint PropAbilityMaxRange = 268443029u;      // 0x10001D95 m_fMaxRange
	private const uint PropSpellMasterDid = 268440011u;       // 0x100011CB Spell_Master
	private const uint PropEffectOnSpellEffects = 268438157u; // 0x10000A8D Effect_OnSpellEffects
	private const uint PropEffectName = 268436621u;           // 0x1000048D Effect_Name
	private const uint PropEffectScript = 268437761u;         // 0x10000901 Effect_Script
	private const uint PropEffectPropagatedToClient = 268438088u; // 0x10000A48 Effect_IsPropagatedToClient (0 = hidden helper effect, never in GetActiveEffects)
	private readonly Dictionary<uint, float> _abilityMaxRangeCache = new Dictionary<uint, float>();
	private DateTime _lastGameRangeLogUtc = DateTime.MinValue;

	private static uint PropToUInt(IProperty prop)
	{
		if (prop is IUInt32Property u && u.UInt32Value.HasValue) return u.UInt32Value.Value;
		if (prop is IInt32Property i && i.Int32Value.HasValue) return (uint)i.Int32Value.Value;
		if (prop is IByteProperty b) return b.ByteValue;
		return 0u;
	}

	// Game range of the ability in feet (Action_Action_m_fMaxRange). 0 = not set
	// on the ability (weapon attacks), never "zero range".
	private float AbilityGameMaxRange(RotationAbility ability)
	{
		uint? did = ability?.ReferenceDid;
		if (!did.HasValue || did.Value == 0u) return 0f;
		float cached;
		if (_abilityMaxRangeCache.TryGetValue(did.Value, out cached)) return cached;
		float range = 0f;
		try
		{
			IPropertyCollection props = _gameDataProvider?.PropertyMaster?.GetPropertyCollection(did.Value);
			IProperty prop = props?.GetProperty(PropAbilityMaxRange);
			if (prop is IFloatProperty f && f.FloatValue.HasValue) range = f.FloatValue.Value;
			else if (prop != null) range = PropToUInt(prop);
		}
		catch { range = 0f; }
		_abilityMaxRangeCache[did.Value] = range;
		return range;
	}

	// True when the selected enemy is farther than the ability's game range.
	private bool IsOutOfAbilityGameRange(RotationAbility ability, out double dist, out double range)
	{
		dist = 0.0;
		range = AbilityGameMaxRange(ability);
		if (range <= 0.0) return false;
		IEntity self = _currentEntity;
		IEntity tgt = _selectedObject;
		if (self == null || tgt == null || !IsCountedEnemy(tgt)) return false;
		Vector3? sp = GetEntityWorldPosition(self);
		Vector3? tp = GetEntityWorldPosition(tgt);
		if (!sp.HasValue || !tp.HasValue) return false;
		dist = Distance(sp.Value, tp.Value);
		return dist > range;
	}
	private readonly Dictionary<uint, bool> _abilityNeedsLosCache = new Dictionary<uint, bool>();

	private bool AbilityNeedsLineOfSight(RotationAbility ability)
	{
		uint? did = ability?.ReferenceDid;
		if (!did.HasValue || did.Value == 0u)
		{
			return true;
		}
		bool cached;
		if (_abilityNeedsLosCache.TryGetValue(did.Value, out cached))
		{
			return cached;
		}
		bool needs = true;
		try
		{
			IPropertyCollection props = _gameDataProvider?.PropertyMaster?.GetPropertyCollection(did.Value);
			if (props != null)
			{
				IProperty prop = props.GetProperty(PropAbilityNeedsLos);
				if (prop != null)
				{
					uint v = 0u;
					if (prop is IUInt32Property u && u.UInt32Value.HasValue) { v = u.UInt32Value.Value; }
					else if (prop is IInt32Property i && i.Int32Value.HasValue) { v = (uint)i.Int32Value.Value; }
					else if (prop is IByteProperty b) { v = b.ByteValue; }
					else if (prop is IEnumProperty) { uint.TryParse(Convert.ToString(prop.Value), out v); }
					needs = v != 0u;
				}
			}
		}
		catch
		{
			needs = true;
		}
		_abilityNeedsLosCache[did.Value] = needs;
		return needs;
	}

	// True when at least one rotation ability needs line of sight, or when that
	// is unknown. False only when every rotation ability is known to work
	// without line of sight (for example Shoot First and Caustic Shot).
	private bool RotationNeedsLineOfSight()
	{
		List<RotationAbility> list = ActiveRotation;
		if (list == null || list.Count == 0)
		{
			return true;
		}
		for (int i = 0; i < list.Count; i++)
		{
			if (AbilityNeedsLineOfSight(list[i]))
			{
				return true;
			}
		}
		return false;
	}

	private bool IsSelectedTargetBehindWall()
	{
		try
		{
			IEntity self = _currentEntity;
			IEntity tgt = _selectedObject;
			if (self == null || tgt == null || tgt.InstanceId == 0UL || tgt.InstanceId == self.InstanceId)
			{
				return false;
			}
			if (!IsCountedEnemy(tgt))
			{
				return false;
			}
			Vector3? selfPos = GetEntityWorldPosition(self);
			Vector3? tgtPos = GetEntityWorldPosition(tgt);
			if (!selfPos.HasValue || !tgtPos.HasValue)
			{
				return false;
			}
			// No position yet (too far to render): nothing to test on the map.
			if (tgtPos.Value.X == 0f && tgtPos.Value.Y == 0f && tgtPos.Value.Z == 0f)
			{
				return false;
			}
			ILocation sl = self.Location;
			if (sl == null)
			{
				return false;
			}
			WorldLos.Init(_gameDataProvider, Log);
			ILocation tl = tgt.Location;
			byte tx = tl != null ? tl.LandblockX : sl.LandblockX;
			byte ty = tl != null ? tl.LandblockY : sl.LandblockY;
			WorldLos.LineResult terrain = WorldLos.CheckTerrain(selfPos.Value, tgtPos.Value, sl.Region, sl.LandblockX, sl.LandblockY, tx, ty, GetOpenDoorPositions());
			if (terrain == WorldLos.LineResult.Blocked)
			{
				_lastSelectedBlockWhy = "wall(" + WorldLos.LastRule + ")";
				return true;
			}
			if (terrain == WorldLos.LineResult.Unknown && WorldLos.Enabled)
			{
				_lastSelectedBlockWhy = "loading";
				return true;
			}
			if (DoorBlocksLine(self, tgt, selfPos.Value, tgtPos.Value))
			{
				_lastSelectedBlockWhy = "door";
				return true;
			}
			return false;
		}
		catch
		{
			return false;
		}
	}

	// True when a wall, object or closed door sits between the player and the target.
	private bool IsLosBlocked(IEntity entity, IEntity self)
	{
		if (entity == null || self == null)
		{
			return false;
		}
		Vector3? selfPos = GetEntityWorldPosition(self);
		Vector3? tgtPos = GetEntityWorldPosition(entity);
		if (!selfPos.HasValue || !tgtPos.HasValue)
		{
			return false;
		}
		if (tgtPos.Value.X == 0f && tgtPos.Value.Y == 0f && tgtPos.Value.Z == 0f)
		{
			return false;
		}
		ILocation sl = self.Location;
		if (sl == null)
		{
			return false;
		}
		WorldLos.Init(_gameDataProvider, Log);
		ILocation tl = entity.Location;
		byte tx = tl != null ? tl.LandblockX : sl.LandblockX;
		byte ty = tl != null ? tl.LandblockY : sl.LandblockY;
		WorldLos.LineResult terrain = WorldLos.CheckTerrain(selfPos.Value, tgtPos.Value, sl.Region, sl.LandblockX, sl.LandblockY, tx, ty, GetOpenDoorPositions());
		if (terrain == WorldLos.LineResult.Blocked)
		{
			_atRejLosGeo++;
			LogLosBlocked(entity, selfPos.Value, tgtPos.Value, "wall(" + WorldLos.LastRule + ")");
			return true;
		}
		if (terrain == WorldLos.LineResult.Unknown)
		{
			_atRejLosUnknown++;
			// Map geometry for this line is not loaded yet. Do not treat the
			// target as visible: that picks mobs behind walls right after a
			// zone or area change.
			if (WorldLos.Enabled)
			{
				LogLosBlocked(entity, selfPos.Value, tgtPos.Value, "loading");
				return true;
			}
		}
		else if (terrain == WorldLos.LineResult.Clear && (DateTime.UtcNow - _lastLosClearLogUtc).TotalSeconds >= 2.0)
		{
			_lastLosClearLogUtc = DateTime.UtcNow;
			Log($"AUTOTARGET LOS: clear '{entity?.Name}' id={entity?.InstanceId ?? 0UL} self=({selfPos.Value.X:F1},{selfPos.Value.Y:F1},{selfPos.Value.Z:F1}) tgt=({tgtPos.Value.X:F1},{tgtPos.Value.Y:F1},{tgtPos.Value.Z:F1})");
		}
		if (DoorBlocksLine(self, entity, selfPos.Value, tgtPos.Value))
		{
			_atRejLosDoor++;
			LogLosBlocked(entity, selfPos.Value, tgtPos.Value, "door");
			return true;
		}
		return false;
	}

	private bool TargetIsRejected(IEntity entity, IEntity self)
	{
		if (IsTargetBlocked(entity.InstanceId))
		{
			_atRejBlocked++;
			return true;
		}
		if (IsVisibilityRejected(entity))
		{
			_atRejInvisible++;
			return true;
		}
		if (!IsCountedEnemy(entity))
		{
			_atRejNotEnemy++;
			return true;
		}
		if (IsEntityDead(entity))
		{
			_atRejDead++;
			return true;
		}
		if (!(entity.Location?.Position).HasValue)
		{
			_atRejNoPos++;
			return true;
		}
		// An object with no real position (0,0,0) cannot be seen or cast at.
		// A line check to the world origin would always hit a wall, so skip it here.
		Vector3? worldPos = GetEntityWorldPosition(entity);
		if (!worldPos.HasValue || (MathF.Abs(worldPos.Value.X) < 1f && MathF.Abs(worldPos.Value.Y) < 1f))
		{
			_atRejNoPos++;
			return true;
		}
		Vector3? selfWorldPos = GetEntityWorldPosition(self);
		if (selfWorldPos.HasValue && IsHeightRejected(selfWorldPos.Value, worldPos.Value))
		{
			_atRejHeight++;
			return true;
		}
		if (IsLosBlocked(entity, self))
		{
			return true;
		}
		return false;
	}

	private bool IsChampion(IEntity entity)
	{
		if (entity == null)
		{
			return false;
		}
		try
		{
			long? value = ReadPropertyLong(entity.GetProperty(ChampionTypePropertyDid));
			return value.HasValue && value.Value != 0L;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>
	/// Applies a single ability's ChampionFilter to the current target.
	/// "Any" allows everything (so untouched abilities behave as before).
	/// </summary>
	private static bool ChampionFilterAllows(RotationAbility ability, bool targetIsChampion)
	{
		if (ability == null)
		{
			return true;
		}
		string filter = ability.ChampionFilter;
		if (string.IsNullOrEmpty(filter) || filter == "Any")
		{
			return true;
		}
		if (filter == "Champions only")
		{
			return targetIsChampion;
		}
		if (filter == "Skip champions")
		{
			return !targetIsChampion;
		}
		return true;
	}

	// Condition_Hidden (DID 268443707) = 1 on enemies the game keeps hidden
	// (for example Slavering Mist Wolf in the mist; its Render_Draw is 0 then).
	private static bool IsHiddenCondition(IEntity entity)
	{
		try
		{
			long? hidden = ReadPropertyLong(entity?.GetProperty(268443707u));
			return hidden.HasValue && hidden.Value > 0;
		}
		catch
		{
			return false;
		}
	}

	private bool IsHostileEntity(IEntity entity, bool includeHidden = false)
	{
		try
		{
			if (entity == null || entity.InstanceId == 0L || entity.IsDeleted)
			{
				return false;
			}
			if (entity.InstanceId == _gameDataProvider?.GetCurrentCharacterId().GetValueOrDefault())
			{
				return false;
			}
			// DH5: vitals are only kept current for tracked entities, so a null
			// HitPoints_Current means "unknown", NOT "dead". Only reject confirmed deaths.
			if (IsEntityDead(entity))
			{
				return false;
			}
			if (!string.IsNullOrEmpty(entity.Name))
			{
				var party = _gameDataProvider?.GetPartyMembers();
				if (party != null && party.Any(p => string.Equals(p.Name, entity.Name, StringComparison.OrdinalIgnoreCase)))
				{
					return false;
				}
			}
			// Friendly NPCs use the same Monster weenie type as enemies (Vasiliy
			// Ivanych is 0x0001004F). The client marks who can be attacked:
			// real enemies have Combat_IsPotentialPlayerFriend = 0 and
			// CL_IsAPlayerAttackTarget = 1; friendlies have 1 and 0.
			if (ReadPropertyBool(entity.GetProperty(268448000u)) == true)
			{
				return false;
			}
			// Hidden enemies (for example Slavering Mist Wolf) publish
			// Condition_Hidden = 1. The game does not draw them, so the player
			// cannot see them and must not attack them.
			if (!includeHidden && IsHiddenCondition(entity))
			{
				return false;
			}
			long? playerAttackTarget = ReadPropertyLong(entity.GetProperty(268437923u));
			if (playerAttackTarget.HasValue)
			{
				return playerAttackTarget.Value > 0;
			}
			// DH5 SDK: IProperty is not IConvertible, so Convert.ToBoolean(property) always threw.
			if (ReadPropertyBool(entity.GetProperty(268437503u)) == true)
			{
				return true;
			}
			long? attackable = ReadPropertyLong(entity.GetProperty(268435581u));
			if (attackable.HasValue)
			{
				return attackable.Value > 0;
			}
			uint? weenieType = entity.WeeniePropertyCollection?.GetEnumProperty(287u)?.UInt32Value;
			if (weenieType.HasValue)
			{
				switch ((WeenieType)weenieType.Value)
				{
				case WeenieType.Trap:
				case WeenieType.Chest:
				case WeenieType.Door:
				case WeenieType.Collectable:
				case WeenieType.Henchman:
				case WeenieType.Restpoint:
				case WeenieType.Mount:
				case WeenieType.CosmeticPet:
					return false;
				}
				// Canonical hostility test from the SDK enum: only MajorWeenieType.Monster
				// (0x0001004F) is a monster. NPC (0x0000004F), RealNPC (0x0002004F),
				// Player (0x0000001F) etc. must NOT be treated as enemies.
				if ((weenieType.Value & (uint)MajorWeenieType.MajorTypeMask) == ((uint)MajorWeenieType.Monster & (uint)MajorWeenieType.MajorTypeMask) && (weenieType.Value & 0x10000u) != 0u)
				{
					return true;
				}
			}
			return false;
		}
		catch
		{
		}
		return false;
	}

	private double Distance(Vector3 a, Vector3 b)
	{
		double num = a.X - b.X;
		double num2 = a.Y - b.Y;
		return Math.Sqrt(num * num + num2 * num2);
	}

	internal double? GetTargetDistance()
	{
		try
		{
			IEntity entity = _currentEntity;
			if (entity == null || !(entity.Location?.Position).HasValue)
			{
				return null;
			}
			Vector3 value = entity.Location.Position.Value;
			IEntity entity2 = _selectedObject;
			if (entity2 == null || !(entity2.Location?.Position).HasValue)
			{
				return null;
			}
			Vector3 value2 = entity2.Location.Position.Value;
			return Distance(value, value2);
		}
		catch
		{
			return null;
		}
	}

	// Radius used by the "Near" column (MinNearbyEnemies) when counting enemies.
	// Deliberately independent of AutoTargetMaxRange, which only controls the
	// "Auto target furthest/closest enemy" feature. Counted around the current
	// selected hostile target (not around the player) so the gate reflects how
	// many enemies an AoE actually lands on rather than a wide room sweep.
	// Tunable via config.NearRadiusUnits (default 6u - AoE reach).
	private double NearbyEnemyCountRadius
	{
		get
		{
			RotationConfig config = _config;
			float configured = (config != null) ? config.NearRadiusUnits : 0f;
			return (configured > 0f) ? configured : 6.0;
		}
	}

	// Verified empirically against CameraView.Target (which DH guarantees is the
	// player in absolute world coords): 160 * LandblockX + localX matches exactly.
	private const float LandblockSize = 160f;

	private static Vector3? GetWorldPosition(ILocation location, Vector3? fallback)
	{
		try
		{
			Vector3? local = location?.Position ?? fallback;
			if (!local.HasValue)
			{
				return null;
			}
			Vector3 position = local.Value;
			if (location == null || location.LandblockRaw == uint.MaxValue)
			{
				return position;
			}
			return new Vector3((float)location.LandblockX * LandblockSize + position.X, (float)location.LandblockY * LandblockSize + position.Y, position.Z);
		}
		catch
		{
			return null;
		}
	}

	// Positions are landblock-local; normalize to world space so distances are
	// valid across cell/landblock borders. LandblockRaw == 0xFFFFFFFF means the
	// object is too far away to be rendered (no reliable landblock).
	private static Vector3? GetEntityWorldPosition(IEntity entity)
	{
		if (entity == null)
		{
			return null;
		}
		return GetWorldPosition(entity.Location, entity.Position);
	}

	// Anchor for the "Near" count: the selected hostile target when there is
	// one, otherwise the player.
	private IEntity GetNearbyCountAnchor(IEntity self)
	{
		IEntity selected = _selectedObject;
		if (selected != null && selected.InstanceId != (self?.InstanceId ?? 0UL) && IsCountedEnemy(selected) && GetEntityWorldPosition(selected).HasValue)
		{
			return selected;
		}
		return self;
	}

	internal int CountNearbyEnemies()
	{
		try
		{
			IEntity current = _currentEntity;
			IEntity anchor = GetNearbyCountAnchor(current);
			Vector3? anchorPos = GetEntityWorldPosition(anchor);
			if (anchor == null || !anchorPos.HasValue)
			{
				return 0;
			}
			double num = NearbyEnemyCountRadius;
			IReadOnlyList<IEntity> readOnlyCollection = GetEntitiesSnapshot();
			if (readOnlyCollection == null || readOnlyCollection.Count == 0)
			{
				return 0;
			}
			int num2 = ((anchor != current && IsCountedEnemy(anchor)) ? 1 : 0);
			HashSet<ulong> seen = new HashSet<ulong>();
			ulong anchorId = anchor.InstanceId;
			foreach (IEntity item in readOnlyCollection)
			{
				if (item == null)
				{
					continue;
				}
				if (item.InstanceId != 0UL && !seen.Add(item.InstanceId))
				{
					continue;
				}
				if (anchorId != 0UL && item.InstanceId == anchorId)
				{
					continue;
				}
				if (!IsCountedEnemy(item))
				{
					continue;
				}
				Vector3? vector = GetEntityWorldPosition(item);
				if (vector.HasValue && Distance(anchorPos.Value, vector.Value) <= num)
				{
					num2++;
				}
			}
			return num2;
		}
		catch
		{
			return 0;
		}
	}

		// Clustered enemy count: how many counted enemies are within ClusterRadius of the
		// densest center. Used for AoE gating so spread-out packs don't trigger AoE abilities.
		internal int CountClusteredEnemies()
		{
			try
			{
				IEntity current = _currentEntity;
				IEntity anchor = GetNearbyCountAnchor(current);
				Vector3? anchorPos = GetEntityWorldPosition(anchor);
				if (anchor == null || !anchorPos.HasValue)
				{
					return 0;
				}
				double nearRadius = NearbyEnemyCountRadius;
				double clusterRadius = (_config != null && _config.ClusterRadius > 0) ? _config.ClusterRadius : 10.0;
				IReadOnlyList<IEntity> snapshot = GetEntitiesSnapshot();
				if (snapshot == null || snapshot.Count == 0)
				{
					return 0;
				}
				List<Vector3> points = new List<Vector3>();
				// anchor itself counts as a point if it's a counted enemy
				if (anchor != current && IsCountedEnemy(anchor))
				{
					points.Add(anchorPos.Value);
				}
				ulong anchorId = anchor.InstanceId;
				HashSet<ulong> seen = new HashSet<ulong>();
				foreach (IEntity item in snapshot)
				{
					if (item == null)
					{
						continue;
					}
					if (item.InstanceId != 0UL && !seen.Add(item.InstanceId))
					{
						continue;
					}
					if (anchorId != 0UL && item.InstanceId == anchorId)
					{
						continue;
					}
					if (!IsCountedEnemy(item))
					{
						continue;
					}
					Vector3? vp = GetEntityWorldPosition(item);
					if (!vp.HasValue)
					{
						continue;
					}
					if (Distance(anchorPos.Value, vp.Value) > nearRadius)
					{
						continue;
					}
					points.Add(vp.Value);
				}
				if (points.Count == 0)
				{
					return 0;
				}
				int maxCluster = 0;
				foreach (Vector3 center in points)
				{
					int c = 0;
					foreach (Vector3 p in points)
					{
						if (Distance(center, p) <= clusterRadius)
						{
							c++;
						}
					}
					if (c > maxCluster)
					{
						maxCluster = c;
					}
				}
				return maxCluster;
			}
			catch
			{
				return 0;
			}
		}
	// destructibles (barrels, crates, collectables) are not enemies for AoE gating.
	private bool IsCountedEnemy(IEntity entity)
	{
		if (entity == null || !IsHostileEntity(entity))
		{
			return false;
		}
		uint? weenieType = entity.WeeniePropertyCollection?.GetEnumProperty(287u)?.UInt32Value;
		if (!weenieType.HasValue)
		{
			return true;
		}
		switch ((WeenieType)weenieType.Value)
		{
		case WeenieType.Breakable:
		case WeenieType.Collectable:
		case WeenieType.Chest:
		case WeenieType.Door:
		case WeenieType.Trap:
		case WeenieType.Mount:
		case WeenieType.CosmeticPet:
		case WeenieType.Henchman:
		case WeenieType.Restpoint:
			return false;
		}
		return true;
	}

	// Returns the current entity list, refreshing it on demand when the frame
	// cache is empty (e.g. ClientFrameStep did not run or failed).
	private IReadOnlyList<IEntity> GetEntitiesSnapshot()
	{
		IReadOnlyList<IEntity> list = _entities;
		if (list != null && list.Count > 0)
		{
			return list;
		}
		try
		{
			list = _gameDataProvider?.GetEntitiesAsync().ConfigureAwait(false).GetAwaiter().GetResult();
			if (list != null && list.Count > 0)
			{
				_entities = list;
			}
		}
		catch
		{
			list = _entities;
		}
		return list ?? System.Array.Empty<IEntity>();
	}

	// Diagnostic: explains why a "Near" (MinNearbyEnemies) ability is being blocked.
	internal string DescribeNearbyCensus()
	{
		try
		{
			IEntity current = _currentEntity;
			IEntity anchor = GetNearbyCountAnchor(current);
			Vector3? myPos = GetEntityWorldPosition(anchor);
			double num = NearbyEnemyCountRadius;
			IReadOnlyList<IEntity> readOnlyCollection = GetEntitiesSnapshot();
			int total = readOnlyCollection?.Count ?? 0;
			int withPos = 0;
			int alive = 0;
			ulong anchorId = anchor?.InstanceId ?? 0UL;
			string anchorName = anchor?.Name ?? "none";
			List<(double Dist, string Text)> nearest = new List<(double, string)>();
			if (readOnlyCollection != null && myPos.HasValue)
			{
				foreach (IEntity item in readOnlyCollection)
				{
					if (item == null)
					{
						continue;
					}
					if (anchorId != 0UL && item.InstanceId == anchorId)
					{
						continue;
					}
					Vector3? vector = GetEntityWorldPosition(item);
					if (!vector.HasValue)
					{
						continue;
					}
					withPos++;
					if (item.HitPoints_Current.HasValue && item.HitPoints_Current.Value <= 0)
					{
						continue;
					}
					alive++;
					uint? weenieType = item.WeeniePropertyCollection?.GetEnumProperty(287u)?.UInt32Value;
					long? atk = ReadPropertyLong(item.GetProperty(268435581u));
					string hostileMark = IsCountedEnemy(item) ? "COUNTED" : (IsHostileEntity(item) ? "not-counted" : "no");
					nearest.Add((Distance(myPos.Value, vector.Value), $"{item.Name}[wt=0x{weenieType.GetValueOrDefault():X},atk={(atk.HasValue ? atk.Value.ToString() : "?")},{hostileMark}]"));
				}
			}
			nearest.Sort((a, b) => a.Dist.CompareTo(b.Dist));
			string text = string.Join(", ", nearest.Take(6).Select(x => $"{x.Text}@{x.Dist:F0}u"));
			return $"census anchor={anchorName} radius={num:F0} entities={total} withPos={withPos} alive={alive} hostileInRange={CountNearbyEnemies()} clustered={CountClusteredEnemies()} near=[{text}]";
		}
		catch (Exception ex)
		{
			return "census failed: " + ex.Message;
		}
	}

	// Checks each party member (not self) for a buff that needs a recast.
	// The SDK has no effect list for other players, so a per-member timer is used.
	// Returns the member id to cast on, or null when every member is still buffed.
	internal ulong? FindPartyMemberNeedingBuff(RotationAbility ability, DateTime utcNow)
	{
		try
		{
			IReadOnlyList<IPartyMember> members = _gameDataProvider?.GetPartyMembers();
			if (members == null || members.Count == 0)
			{
				return null;
			}
			ulong? selfId = _gameDataProvider?.GetCurrentCharacterId();
			uint refDid = ability.ReferenceDid.GetValueOrDefault();
			long durMs = (long)ability.DurationMinutes * 60000L + (long)ability.DurationSeconds * 1000L;
			if (durMs <= 0)
			{
				durMs = ability.BuffDurationMs;
			}
			if (durMs <= 0)
			{
				TryLearnBuffDuration(ability);
				durMs = (long)ability.DurationMinutes * 60000L + (long)ability.DurationSeconds * 1000L;
			}
			if (durMs <= 0)
			{
				long tableMs = LookupBuffDurationFromTable(ability.Name);
				if (tableMs > 0)
				{
					SetBuffDuration(ability, (float)tableMs / 1000f);
					durMs = tableMs;
				}
			}
			if (durMs <= 0)
			{
				durMs = 300000L;
			}
			if (durMs > 2000L)
			{
				durMs -= 1500L;
			}
			Vector3? myPos = GetWorldPosition(_currentEntity?.Location, _currentEntity?.Position);
			double maxRange = (_config != null && _config.HealRange > 0.0) ? _config.HealRange : 60.0;
			if (maxRange < 30.0)
			{
				maxRange = 30.0;
			}
			foreach (IPartyMember member in members)
			{
				if (member == null)
				{
					continue;
				}
				if (selfId.HasValue && member.Id == selfId.Value)
				{
					continue;
				}
				if (_seenPartyMembers.TryAdd(member.Id, 1))
				{
					ClearPartyBuffTimesForMember(member.Id);
				}
				string key = PartyBuffKey(refDid, member.Id, ability.Name);
				if (IsBuffRetryBlocked("party|" + key, utcNow))
				{
					continue;
				}
				string logKey = "party:" + key;
				DateTime skipLog;
				if (!member.IsValid() || !member.Connected() || member.HitPoints <= 0 || member.MaxHitPoints <= 0)
				{
					if (!_buffStateLogUtc.TryGetValue("dead:" + logKey, out skipLog) || (utcNow - skipLog).TotalSeconds >= 5.0)
					{
						_buffStateLogUtc["dead:" + logKey] = utcNow;
						BuffLog($"BUFF MEMBER [{member.Name}] [{ability.Name}]: skip — member dead or offline ({member.HitPoints}/{member.MaxHitPoints})");
					}
					continue;
				}
				if (myPos.HasValue && GetWorldPosition(member.Location, null) is Vector3 memberPos)
				{
					double dx = myPos.Value.X - memberPos.X;
					double dy = myPos.Value.Y - memberPos.Y;
					double rangeDist = Math.Sqrt(dx * dx + dy * dy);
					if (rangeDist > maxRange)
					{
						if (!_buffStateLogUtc.TryGetValue("range:" + logKey, out skipLog) || (utcNow - skipLog).TotalSeconds >= 5.0)
						{
							_buffStateLogUtc["range:" + logKey] = utcNow;
							BuffLog($"BUFF MEMBER [{member.Name}] [{ability.Name}]: skip — out of range ({rangeDist:F1}u > {maxRange:F1}u)");
						}
						continue;
					}
				}
				DateTime last;
				if (TryGetPartyBuffTime(key, out last))
				{
					double elapsedMs = (utcNow - last).TotalMilliseconds;
					if (elapsedMs < (double)durMs)
					{
						continue;
					}
					DateTime lastLog;
					if (!_buffStateLogUtc.TryGetValue(logKey, out lastLog) || (utcNow - lastLog).TotalSeconds >= 5.0)
					{
						_buffStateLogUtc[logKey] = utcNow;
						BuffLog($"BUFF MEMBER [{member.Name}] [{ability.Name}]: timer ran out ({elapsedMs / 1000.0:F0}s) — recast");
					}
				}
				else
				{
					DateTime lastLog;
					if (!_buffStateLogUtc.TryGetValue(logKey, out lastLog) || (utcNow - lastLog).TotalSeconds >= 5.0)
					{
						_buffStateLogUtc[logKey] = utcNow;
						BuffLog($"BUFF MEMBER [{member.Name}] [{ability.Name}]: no buff timer yet — cast");
					}
				}
				// The timer is set only after the cast fires (in the pending-buff handler).
				return member.Id;
			}
		}
		catch (Exception ex)
		{
			Log("FindPartyMemberNeedingBuff error: " + ex.Message);
		}
		return null;
	}

	internal bool IsToggleActive(uint referenceDid, string abilityName, IReadOnlyList<uint> extraEffectDids = null)
	{
		try
		{
			BuffManager buffManager = BuffManager;
			if (buffManager != null)
			{
				return buffManager.IsEffectActive(referenceDid, abilityName, extraEffectDids);
			}
		}
		catch
		{
		}
		return false;
	}

	internal void TryLearnBuffDuration(RotationAbility ability)
	{
		if (ability == null || ability.DurationMinutes > 0 || ability.DurationSeconds > 0)
		{
			return;
		}
		try
		{
			uint value = ability.ReferenceDid.GetValueOrDefault();
			BuffManager buffManager = BuffManager;
			if (value == 0 || buffManager == null)
			{
				return;
			}
			if (buffManager.TryGetDuration(value, out float durationSeconds, out DateTime startedUtc))
			{
				SetBuffDuration(ability, durationSeconds);
				if (ability.LastFired == DateTime.MinValue)
				{
					ability.LastFired = startedUtc;
				}
			}
		}
		catch
		{
		}
	}

	private bool _buffEffectPrefillDone;

	// Fills each buff's effect DID list from the spell template
	// (Effect_OnSpellEffects). Works when the effect has no Effect_SpellDID
	// (Ram's Might). Runs once, then saves bufforder.json.
	private const uint PropAbilityMaxActivations = 268442921u; // 0x10001D29 Action_Action_m_MaxActivationsEquation

	// Reads the "uses per rest" list from the ability data. The equation holds
	// only the max count on the abilities seen so far (for example Arcane
	// Initiate 10, Dragonmark of Healing 3/2/1, No Step Missed 5).
	private static int ReadMaxActivations(IPropertyMaster pm, uint did)
	{
		try
		{
			IProperty prop = pm.GetPropertyCollection(did)?.GetProperty(PropAbilityMaxActivations);
			if (prop is IArrayProperty array)
			{
				foreach (IProperty entry in array.Properties)
				{
					uint v = PropToUInt(entry);
					if (v > 0u && v < 1000u) return (int)v;
				}
			}
			else if (prop != null)
			{
				uint v = PropToUInt(prop);
				if (v > 0u && v < 1000u) return (int)v;
			}
		}
		catch
		{
		}
		return 0;
	}

	internal void PrefillUsesPerRest()
	{
		if (_usesPerRestPrefillDone) return;
		_usesPerRestPrefillDone = true;
		IPropertyMaster pm = _gameDataProvider?.PropertyMaster;
		if (pm == null) return;
		bool changed = false;
		try
		{
			lock (_lock)
			{
				foreach (RotationAbility a in Rotation.Concat(NukeRotation).Concat(BuffOrder).Concat(Emergency).Concat(ToggleBuffs))
				{
					if (a == null || !a.ReferenceDid.HasValue || a.ReferenceDid.Value == 0u || a.UsesPerRest > 0) continue;
					int max = ReadMaxActivations(pm, a.ReferenceDid.Value);
					if (max > 0)
					{
						a.UsesPerRest = max;
						changed = true;
						Log($"USES PER REST [{a.Name}] = {max} (from game data)");
					}
				}
			}
		}
		catch { }
		if (changed)
		{
			SaveRotation();
			SaveNukeRotation();
			SaveBuffOrder();
			SaveEmergency();
			SaveToggleBuffs();
		}
	}

	internal void PrefillBuffEffectDids()
	{
		if (_buffEffectPrefillDone) return;
		IPropertyMaster pm = _gameDataProvider?.PropertyMaster;
		if (pm == null || BuffOrder == null || BuffOrder.Count == 0) return;
		_buffEffectPrefillDone = true;
		bool anyChanged = false;
		try
		{
			for (int i = 0; i < BuffOrder.Count; i++)
			{
				RotationAbility ability = BuffOrder[i];
				if (ability == null || !ability.ReferenceDid.HasValue || ability.ReferenceDid.Value == 0u) continue;
				uint refDid = ability.ReferenceDid.Value;
				uint spellDid = refDid;
				try
				{
					IPropertyCollection refProps = pm.GetPropertyCollection(refDid);
					uint master = refProps != null ? PropToUInt(refProps.GetProperty(PropSpellMasterDid)) : 0u;
					if (master != 0u) spellDid = master;
				}
				catch { }
				List<uint> found = new List<uint>();
				try
				{
					IPropertyCollection spellProps = pm.GetPropertyCollection(spellDid);
					CollectEffectDidsFromProps(pm, spellProps?.GetProperty(PropEffectOnSpellEffects), found, 0);
					if (found.Count == 0 && spellDid != refDid)
					{
						IPropertyCollection selfProps = pm.GetPropertyCollection(refDid);
						CollectEffectDidsFromProps(pm, selfProps?.GetProperty(PropEffectOnSpellEffects), found, 0);
					}
				}
				catch { }
				if (found.Count == 0) continue;
				if (ability.EffectDids == null) ability.EffectDids = new List<uint>();
				bool changed = false;
				List<string> added = new List<string>();
				for (int j = 0; j < found.Count; j++)
				{
					if (!ability.EffectDids.Contains(found[j]))
					{
						ability.EffectDids.Add(found[j]);
						added.Add($"0x{found[j]:X8}");
						changed = true;
					}
				}
				if (changed)
				{
					anyChanged = true;
					Log($"BUFF EFFECT DIDS [{ability.Name}] from game data: {string.Join(", ", added)}");
				}
			}
		}
		catch { }
		if (anyChanged) SaveBuffOrder();
	}

	// Walks a nested property array and keeps DIDs that are effect templates
	// (they carry Effect_Name or Effect_Script).
	private static void CollectEffectDidsFromProps(IPropertyMaster pm, IProperty prop, List<uint> found, int depth)
	{
		if (prop == null || pm == null || depth > 4) return;
		try
		{
			if (prop is IArrayProperty array)
			{
				foreach (IProperty entry in array.Properties) CollectEffectDidsFromProps(pm, entry, found, depth + 1);
				return;
			}
			if (prop is IPropertyCollection collection)
			{
				foreach (IProperty entry2 in collection.Properties) CollectEffectDidsFromProps(pm, entry2, found, depth + 1);
				return;
			}
			uint value = PropToUInt(prop);
			if (value < 0x70000000u || value > 0x7FFFFFFFu || found.Contains(value)) return;
			IPropertyCollection props = pm.GetPropertyCollection(value);
			if (props != null && (props.GetProperty(PropEffectName) != null || props.GetProperty(PropEffectScript) != null))
			{
				// A spell lists helper effects that are not sent to the client.
				// Only effects flagged for the client can show up in GetActiveEffects().
				IProperty propagated = props.GetProperty(PropEffectPropagatedToClient);
				if (propagated != null && PropToUInt(propagated) == 0u) return;
				found.Add(value);
			}
		}
		catch { }
	}

	// Stores a learned spell DID -> effect DID pair on every buff that uses the
	// spell, so the buff is matched by its real effect DID later.
	internal void RememberBuffEffectDid(uint spellDid, uint effectDid)
	{
		if (spellDid == 0u || effectDid == 0u)
		{
			return;
		}
		bool changed = false;
		try
		{
			foreach (RotationAbility ability in BuffOrder)
			{
				if (ability == null || ability.ReferenceDid.GetValueOrDefault() != spellDid)
				{
					continue;
				}
				if (ability.EffectDids == null)
				{
					ability.EffectDids = new List<uint>();
				}
				if (!ability.EffectDids.Contains(effectDid))
				{
					ability.EffectDids.Add(effectDid);
					changed = true;
				}
			}
		}
		catch
		{
		}
		if (changed)
		{
			SaveBuffOrder();
			Log($"BUFF EFFECT DID saved: spell 0x{spellDid:X8} -> effect 0x{effectDid:X8}");
		}
	}

	private void SetBuffDuration(RotationAbility ability, float durSec)
	{
		int num = (int)durSec;
		int num2 = num / 60;
		int num3 = num % 60;
		if (ability.DurationMinutes != num2 || ability.DurationSeconds != num3)
		{
			ability.DurationMinutes = num2;
			ability.DurationSeconds = num3;
			ability.BuffDurationMs = (long)num * 1000L;
			SaveBuffOrder();
			Log($"LEARNED buff duration for {ability.Name}: {num2}m {num3}s ({durSec:F1}s)");
		}
	}

	internal static string SimplifyName(string name)
	{
		if (string.IsNullOrEmpty(name))
		{
			return name;
		}
		int num = name.IndexOf(" (");
		if (num > 0)
		{
			return name.Substring(0, num);
		}
		return name;
	}

	internal long LookupBuffDurationFromTable(string abilityName)
	{
		if (string.IsNullOrEmpty(abilityName))
		{
			return 0L;
		}
		if (BuffDurationTable.TryGetValue(abilityName, out var value))
		{
			Log($"TABLE buff duration {(double)value / 1000.0:F0}s for [{abilityName}]");
			return value;
		}
		string text = SimplifyName(abilityName);
		if (text != abilityName && BuffDurationTable.TryGetValue(text, out value))
		{
			Log($"TABLE buff duration {(double)value / 1000.0:F0}s for [{abilityName}] (via simplified name)");
			return value;
		}
		return 0L;
	}

	internal long DetectCooldownFromDescription(uint did)
	{
		try
		{
			IGameDataProvider gameDataProvider = _gameDataProvider;
			IPropertyMaster propertyMaster = gameDataProvider?.PropertyMaster;
			if (propertyMaster == null)
			{
				return 0L;
			}
			HashSet<uint> visited = new HashSet<uint>();
			long num = ScanTextForDuration(did, propertyMaster, gameDataProvider, visited);
			if (num > 0)
			{
				return num;
			}
			num = ChaseDurationFromDid(did, propertyMaster, gameDataProvider, visited);
			if (num > 0)
			{
				return num;
			}
		}
		catch
		{
		}
		return 0L;
	}

	private long ScanTextForDuration(uint did, IPropertyMaster propMaster, IGameDataProvider gameData, HashSet<uint> visited)
	{
		if (!visited.Add(did))
		{
			return 0L;
		}
		IPropertyCollection propertyCollection = propMaster?.GetPropertyCollection(did);
		if (propertyCollection == null)
		{
			IPropertyCollection propertyCollection2 = gameData?.GetWeenieProperties(did);
			if (propertyCollection2 != null)
			{
				propertyCollection = propertyCollection2;
			}
		}
		if (propertyCollection == null)
		{
			return 0L;
		}
		foreach (IProperty property4 in propertyCollection.Properties)
		{
			string text = null;
			if (property4 is IStringInfoProperty stringInfoProperty)
			{
				text = stringInfoProperty.GetText(propMaster, did, propertyCollection);
			}
			else if (property4 is IStringProperty stringProperty)
			{
				text = stringProperty.StringValue;
			}
			long parsedFromText = BuffDurationParser.ParseFromText(text);
			if (parsedFromText > 0)
			{
				Log($"DETECTED duration {parsedFromText / 1000.0:F1}s for DID 0x{did:X8} from description");
				return parsedFromText;
			}
		}
		try
		{
			IProperty property = propertyCollection.GetProperty(268443083u);
			if (property is IFloatProperty { FloatValue: var floatValue } floatProperty && floatValue > 0f)
			{
				long result6 = (long)(floatProperty.FloatValue * 1000f).Value;
				Log($"  CooldownDuration from action: {floatProperty.FloatValue:F1}s for DID 0x{did:X8}");
				return result6;
			}
			IProperty property2 = propertyCollection.GetProperty(268443084u);
			if (property2 is IFloatProperty { FloatValue: var floatValue2 } floatProperty2 && floatValue2 > 0f)
			{
				long result7 = (long)(floatProperty2.FloatValue * 1000f).Value;
				Log($"  CooldownDuration from action (timer2): {floatProperty2.FloatValue:F1}s for DID 0x{did:X8}");
				return result7;
			}
			IProperty property3 = propertyCollection.GetProperty(268443085u);
			if (property3 is IFloatProperty { FloatValue: var floatValue3 } floatProperty3 && floatValue3 > 0f)
			{
				long result8 = (long)(floatProperty3.FloatValue * 1000f).Value;
				Log($"  CooldownDuration from action (timer3): {floatProperty3.FloatValue:F1}s for DID 0x{did:X8}");
				return result8;
			}
		}
		catch
		{
		}
		return 0L;
	}

	private long ChaseDurationFromDid(uint did, IPropertyMaster propMaster, IGameDataProvider gameData, HashSet<uint> visited)
	{
		try
		{
			IPropertyCollection propertyCollection = propMaster?.GetPropertyCollection(did);
			if (propertyCollection == null)
			{
				return 0L;
			}
			foreach (IProperty property in propertyCollection.Properties)
			{
				uint? num = null;
				if (property is IUInt32Property { UInt32Value: not null } iUInt32Property)
				{
					num = iUInt32Property.UInt32Value.Value;
				}
				else if (property is IInt32Property { Int32Value: var int32Value } int32Property && int32Value.HasValue && int32Value.Value > 0)
				{
					num = (uint)int32Property.Int32Value.Value;
				}
				if (!num.HasValue)
				{
					continue;
				}
				uint value = num.Value;
				if (value > 16777216 && value <= int.MaxValue && !visited.Contains(value))
				{
					long num2 = ScanTextForDuration(value, propMaster, gameData, visited);
					if (num2 > 0)
					{
						return num2;
					}
					num2 = ChaseDurationFromDid(value, propMaster, gameData, visited);
					if (num2 > 0)
					{
						return num2;
					}
				}
			}
		}
		catch
		{
		}
		return 0L;
	}

	internal void OpenSetupSkills()
	{
		try
		{
			SwapToCharacterConfig();
		}
		catch (Exception ex)
		{
			Log("OpenSetupSkills failed: " + ex.Message);
		}
		_showConfigWindow = true;
	}

	private void SwapToCharacterConfig()
	{
		try
		{
			string text = _gameDataProvider?.GetCurrentCharacterNameAsync().GetAwaiter().GetResult();
			if (string.IsNullOrEmpty(text))
			{
				return;
			}
			text = ResolveProfileCharacterName(text);
			ulong num = _gameDataProvider?.GetCurrentCharacterId().GetValueOrDefault() ?? 0;
			if (string.IsNullOrEmpty(_config.CharacterName))
			{
				// Set identity FIRST, then load the per-character file.
				// Never SaveConfig() before loading - that overwrites a stored profile with defaults.
				_config.CharacterName = text;
				_profileCharId = num;
				string expectedPath = GetConfigPath();
				bool hadExistingProfile = !string.IsNullOrEmpty(expectedPath) && File.Exists(expectedPath);
				LoadConfig();
				if (!hadExistingProfile)
				{
					SaveConfig();
				}
				MigrateFromLegacyIfNeeded();
				LoadRotation();
				LoadNukeRotation();
				LoadBuffOrder();
				LoadEmergency();
				LoadToggleBuffs();
				ClearToggleCache();
				BuffManager?.LoadProfile();
				BuffManager?.ResetZoneState();
				Log($"Initialized character '{text}' (id {num})");
				return;
			}
			if (_config.CharacterName == text && _profileCharId == num)
			{
				return;
			}
			SaveRotation();
			SaveNukeRotation();
			SaveBuffOrder();
			SaveEmergency();
			SaveToggleBuffs();
			SaveConfig();
			Log($"Saved profile for '{_config.CharacterName}' (id {_profileCharId})");
			string characterName = _config.CharacterName;
			ulong num2 = _profileCharId;
			_config.CharacterName = text;
			_profileCharId = num;
			LoadConfig();
			LoadRotation();
			LoadNukeRotation();
			LoadBuffOrder();
			LoadEmergency();
			LoadToggleBuffs();
			ClearToggleCache();
			BuffManager?.LoadProfile();
			BuffManager?.ResetZoneState();
			Log($"Switched to character '{text}' (id {num}) (was '{characterName ?? "none"}' id {num2})");
		}
		catch
		{
		}
	}

	private string ResolveProfileCharacterName(string characterName)
	{
		if (string.IsNullOrEmpty(characterName))
		{
			return characterName;
		}
		try
		{
			string accountDir = GetAccountDir();
			if (string.IsNullOrEmpty(accountDir) || !Directory.Exists(accountDir))
			{
				return characterName;
			}
			string safeName = string.Join("_", characterName.Split(Path.GetInvalidFileNameChars()));
			if (Directory.Exists(Path.Combine(accountDir, safeName)))
			{
				return characterName;
			}
			foreach (string directory in Directory.GetDirectories(accountDir))
			{
				string folderName = Path.GetFileName(directory);
				if (string.Equals(folderName, safeName, StringComparison.OrdinalIgnoreCase))
				{
					Log("Profile folder '" + folderName + "' matched character '" + characterName + "' case-insensitively");
					return folderName;
				}
			}
		}
		catch
		{
		}
		return characterName;
	}

	private void AutoLoadCharacterProfileIfChanged()
	{
		DateTime utcNow = DateTime.UtcNow;
		if ((utcNow - _lastCharacterCheckTime).TotalSeconds < 5.0)
		{
			return;
		}
		_lastCharacterCheckTime = utcNow;
		try
		{
			string text = _gameDataProvider?.GetCurrentCharacterNameAsync().GetAwaiter().GetResult();
			if (string.IsNullOrEmpty(text))
			{
				return;
			}
			text = ResolveProfileCharacterName(text);
			ulong num = _gameDataProvider?.GetCurrentCharacterId().GetValueOrDefault() ?? 0;
			if (string.Equals(_config?.CharacterName, text, StringComparison.Ordinal) && _profileCharId == num)
			{
				return;
			}
			Log($"Auto-load: character is '{text}' (id {num}), profile was '{_config?.CharacterName ?? "none"}' (id {_profileCharId}) - switching");
			SwapToCharacterConfig();
		}
		catch (Exception ex)
		{
			Log("Auto-load profile check failed: " + ex.Message);
		}
	}

	private string ProfileRoot => Path.Combine(_pluginFolder, "profiles");

	private string GetServerFolderName()
	{
		try
		{
			string text = _gameDataProvider?.GetServerName();
			if (!string.IsNullOrEmpty(text))
			{
				return string.Join("_", text.Split(Path.GetInvalidFileNameChars()));
			}
		}
		catch
		{
		}
		return "Unknown";
	}

	private string GetAccountFolderName()
	{
		try
		{
			string text = _gameDataProvider?.GetSubscriptionKeyHash(this);
			if (!string.IsNullOrEmpty(text))
			{
				return text;
			}
		}
		catch
		{
		}
		return "Unknown";
	}

	internal string GetAccountDir()
	{
		return Path.Combine(ProfileRoot, GetServerFolderName(), GetAccountFolderName());
	}

	internal string GetProfileDir()
	{
		string text = _config?.CharacterName;
		if (string.IsNullOrEmpty(text))
		{
			return null;
		}
		string path = string.Join("_", text.Split(Path.GetInvalidFileNameChars()));
		return Path.Combine(ProfileRoot, GetServerFolderName(), GetAccountFolderName(), path);
	}

	internal ulong _profileCharId;

	private string GetFileStem()
	{
		string text = _config?.CharacterName;
		if (string.IsNullOrEmpty(text))
		{
			return null;
		}
		string text2 = string.Join("_", text.Split(Path.GetInvalidFileNameChars()));
		ulong num = _profileCharId;
		if (num == 0)
		{
			num = ResolveStoredCharIdForProfile(GetProfileDir(), text2);
		}
		if (num != 0)
		{
			return text2 + "-" + num;
		}
		return text2;
	}

	private ulong ResolveStoredCharIdForProfile(string profileDir, string safeName)
	{
		if (string.IsNullOrEmpty(profileDir) || !Directory.Exists(profileDir))
		{
			return 0L;
		}
		try
		{
			string[] files = Directory.GetFiles(profileDir, safeName + "-*settings.json");
			foreach (string path in files)
			{
				string fileName = Path.GetFileNameWithoutExtension(path);
				if (fileName.StartsWith(safeName + "-", StringComparison.Ordinal))
				{
					string idText = fileName.Substring((safeName + "-").Length);
					if (ulong.TryParse(idText, out var parsed))
					{
						return parsed;
					}
				}
			}
		}
		catch
		{
		}
		return 0L;
	}

	private string GetConfigPath()
	{
		string profileDir = GetProfileDir();
		if (profileDir != null)
		{
			return Path.Combine(profileDir, GetFileStem() + "-settings.json");
		}
		return Path.Combine(_pluginFolder, "RotationHelper.json");
	}

	private string GetSnapshotPath(string suffix)
	{
		string profileDir = GetProfileDir();
		if (profileDir != null)
		{
			return Path.Combine(profileDir, GetFileStem() + suffix);
		}
		return null;
	}

	internal void SaveProfileSnapshot()
	{
		try
		{
			SaveRotation();
			SaveNukeRotation();
			SaveBuffOrder();
			SaveEmergency();
			SaveToggleBuffs();
			SaveConfig();
			JsonSerializerOptions options = new JsonSerializerOptions
			{
				WriteIndented = true
			};
			string[] suffixes = new string[6] { "-rotation.json", "-nuke.json", "-bufforder.json", "-emergency.json", "-toggles.json", "-settings.json" };
			bool wroteAny = false;
			foreach (string suffix in suffixes)
			{
				string livePath = GetSnapshotPath(suffix);
				if (string.IsNullOrEmpty(livePath) || !File.Exists(livePath))
				{
					continue;
				}
				string snapshotPath = GetSnapshotPath("-saved" + suffix);
				File.Copy(livePath, snapshotPath, true);
				wroteAny = true;
			}
			Log(wroteAny ? ("Saved profile snapshot for '" + _config?.CharacterName + "'") : "Save profile snapshot: no files to snapshot");
		}
		catch (Exception ex)
		{
			Log("Save profile snapshot error: " + ex.Message);
		}
	}

	internal bool LoadProfileSnapshot()
	{
		try
		{
			JsonSerializerOptions options = new JsonSerializerOptions
			{
				WriteIndented = true
			};
			string rotationSnapshot = GetSnapshotPath("-saved-rotation.json");
			if (string.IsNullOrEmpty(rotationSnapshot) || !File.Exists(rotationSnapshot))
			{
				return false;
			}
			Rotation = JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(rotationSnapshot), options) ?? new List<RotationAbility>();
			string nukeSnapshot = GetSnapshotPath("-saved-nuke.json");
			NukeRotation = (File.Exists(nukeSnapshot) ? JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(nukeSnapshot), options) : null) ?? new List<RotationAbility>();
			string buffSnapshot = GetSnapshotPath("-saved-bufforder.json");
			BuffOrder = (File.Exists(buffSnapshot) ? JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(buffSnapshot), options) : null) ?? new List<RotationAbility>();
			string emergencySnapshot = GetSnapshotPath("-saved-emergency.json");
			Emergency = (File.Exists(emergencySnapshot) ? JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(emergencySnapshot), options) : null) ?? new List<RotationAbility>();
			string togglesSnapshot = GetSnapshotPath("-saved-toggles.json");
			ToggleBuffs = (File.Exists(togglesSnapshot) ? JsonSerializer.Deserialize<List<RotationAbility>>(File.ReadAllText(togglesSnapshot), options) : null) ?? new List<RotationAbility>();
			string settingsSnapshot = GetSnapshotPath("-saved-settings.json");
			if (File.Exists(settingsSnapshot))
			{
				RotationConfig rotationConfig = JsonSerializer.Deserialize<RotationConfig>(File.ReadAllText(settingsSnapshot), options);
				if (rotationConfig != null)
				{
					string characterName = _config?.CharacterName;
					_config = rotationConfig;
					_config.CharacterName = characterName;
				}
			}
			SaveRotation();
			SaveNukeRotation();
			SaveBuffOrder();
			SaveEmergency();
			SaveToggleBuffs();
			SaveConfig();
			Log("Reverted to saved profile snapshot for '" + _config?.CharacterName + "'");
			return true;
		}
		catch (Exception ex)
		{
			Log("Load profile snapshot error: " + ex.Message);
			return false;
		}
	}

	internal void SaveConfig()
	{
		try
		{
			string configPath = GetConfigPath();
			string directoryName = Path.GetDirectoryName(configPath);
			if (!string.IsNullOrEmpty(directoryName) && !Directory.Exists(directoryName))
			{
				Directory.CreateDirectory(directoryName);
			}
			_config.Save(configPath);
		}
		catch (Exception ex)
		{
			Log("SaveConfig error: " + ex);
		}
	}

		internal void LoadConfig()
		{
			try
			{
				string configPath = GetConfigPath();
				if (File.Exists(configPath))
				{
					RotationConfig rotationConfig = RotationConfig.Load(configPath);
					if (rotationConfig != null)
					{
						string charName = _config?.CharacterName;
						ulong profileId = _profileCharId;
						if (_config != null)
						{
							// Copy loaded values into the existing instance so UI controls
							// that hold a reference to _config keep writing to the live object.
							foreach (System.Reflection.PropertyInfo prop in typeof(RotationConfig).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
							{
								if (prop.CanRead && prop.CanWrite)
								{
									try { prop.SetValue(_config, prop.GetValue(rotationConfig)); } catch { }
								}
							}
						}
						else
						{
							_config = rotationConfig;
						}
						if (!string.IsNullOrEmpty(charName))
							_config.CharacterName = charName;
						_profileCharId = profileId;
						Log("Loaded per-character config for '" + _config.CharacterName + "'");
						return;
					}
				}
				string charName2 = _config?.CharacterName;
				ulong profileId2 = _profileCharId;
				if (_config == null)
					_config = new RotationConfig();
				if (!string.IsNullOrEmpty(charName2))
					_config.CharacterName = charName2;
				_profileCharId = profileId2;
				SaveConfig();
				Log("No profile found for '" + (charName2 ?? "none") + "', saving current settings to profile");
			}
			catch (Exception ex)
			{
				Log("LoadConfig error: " + ex);
			}
		}

	internal string GetCharacterName()
	{
		return _gameDataProvider?.GetCurrentCharacterNameAsync().GetAwaiter().GetResult() ?? "Unknown";
	}

	private string GetRotationPath()
	{
		string profileDir = GetProfileDir();
		if (profileDir != null)
		{
			return Path.Combine(profileDir, GetFileStem() + "-rotation.json");
		}
		return Path.Combine(_pluginFolder, "rotation.json");
	}

	private string GetNukeRotationPath()
	{
		string profileDir = GetProfileDir();
		if (profileDir != null)
		{
			return Path.Combine(profileDir, GetFileStem() + "-nuke.json");
		}
		return Path.Combine(_pluginFolder, "rotation-nuke.json");
	}

	private string GetBuffPath()
	{
		string profileDir = GetProfileDir();
		if (profileDir != null)
		{
			return Path.Combine(profileDir, GetFileStem() + "-bufforder.json");
		}
		return Path.Combine(_pluginFolder, "bufforder.json");
	}

	private string GetEmergencyPath()
	{
		string profileDir = GetProfileDir();
		if (profileDir != null)
		{
			return Path.Combine(profileDir, GetFileStem() + "-emergency.json");
		}
		return Path.Combine(_pluginFolder, "emergency.json");
	}

	private void MigrateFromLegacyIfNeeded()
	{
		string text = _config?.CharacterName;
		if (string.IsNullOrEmpty(text))
		{
			return;
		}
		string text2 = string.Join("_", text.Split(Path.GetInvalidFileNameChars()));
		string targetDir = GetProfileDir();
		if (string.IsNullOrEmpty(targetDir))
		{
			return;
		}
		if (!Directory.Exists(targetDir))
		{
			Directory.CreateDirectory(targetDir);
		}
		string stem = GetFileStem();
		string[] array = new string[4] { "rotation", "bufforder", "emergency", "settings" };
		string[] array2 = new string[4] { "rotation", "bufforder", "emergency", "RotationHelper" };
		for (int i = 0; i < array.Length; i++)
		{
			string text3 = Path.Combine(_pluginFolder, array2[i] + "_" + text2 + ".json");
			if (!File.Exists(text3))
			{
				text3 = Path.Combine(_pluginFolder, "Character profiles", text2, array[i] + ".json");
			}
			string text4 = Path.Combine(targetDir, stem + "-" + array[i] + ".json");
			if (File.Exists(text3) && !File.Exists(text4))
			{
				try
				{
					File.Move(text3, text4);
				}
				catch
				{
				}
			}
		}
		LoadRotation();
		LoadNukeRotation();
		LoadBuffOrder();
		LoadEmergency();
		LoadConfig();
	}

	internal void DumpCharacterProperties(string outputPath)
	{
		try
		{
			IEntity entity = _currentEntity;
			if (entity == null)
			{
				Log("Dump: No character loaded");
				return;
			}
			using StreamWriter streamWriter = new StreamWriter(outputPath, append: false);
			streamWriter.WriteLine($"# Character Property Dump - {entity.Name} - {DateTime.Now}");
			streamWriter.WriteLine($"# InstanceId: 0x{entity.InstanceId:X16}");
			streamWriter.WriteLine($"# WeenieId: 0x{entity.WeenieId.GetValueOrDefault():X8}");
			streamWriter.WriteLine("# Format: 0xPROPERTYID | Name | Value | Type");
			streamWriter.WriteLine();
			DumpPropertyCollection(streamWriter, "PropertyCollection (Instance)", entity.GetCombinedPropertyCollection());
			DumpPropertyCollection(streamWriter, "WeeniePropertyCollection (Base)", entity.WeeniePropertyCollection);
			DumpPropertyCollection(streamWriter, "InstanceProperties", entity.InstanceProperties);
			DumpPropertyCollection(streamWriter, "DetailedProperties", entity.DetailedProperties);
			Log("Dump: wrote " + outputPath);
		}
		catch (Exception ex)
		{
			Log("Dump error: " + ex.Message);
		}
	}

	private static void DumpPropertyCollection(StreamWriter sw, string label, IPropertyCollection collection)
	{
		sw.WriteLine("=== " + label + " ===");
		if (collection?.Properties == null || collection.Properties.Count == 0)
		{
			sw.WriteLine("(empty or null)");
			sw.WriteLine();
			return;
		}
		foreach (IProperty property in collection.Properties)
		{
			IProperty value = property;
			if (value != null)
			{
				try
				{
					sw.WriteLine($"0x{value.PropertyId:X8} | {value.PropertyName ?? "?"} | {value.Value ?? "(null)"} | {value.Type ?? "?"}");
				}
				catch
				{
					sw.WriteLine($"0x{property.PropertyId:X8} | ? | (error reading) | ?");
				}
			}
		}
		sw.WriteLine();
	}

	internal static void WriteAllTextAtomic(string path, string contents)
	{
		string tmp = path + ".tmp";
		File.WriteAllText(tmp, contents);
		if (File.Exists(path))
		{
			File.Replace(tmp, path, null);
		}
		else
		{
			File.Move(tmp, path);
		}
	}

	// Buff log lines carry the character name because rotation.log is shared by all clients.
	internal void BuffLog(string msg)
	{
		string prefix = "";
		try
		{
			string name = _config?.CharacterName;
			if (!string.IsNullOrEmpty(name))
			{
				prefix = "[" + name + "] ";
			}
		}
		catch
		{
		}
		Log(prefix + msg);
	}

	internal void Log(string msg)
	{
		lock (_logLock)
		{
			try
			{
				string text = Path.Combine(AppDataDir, "rotation.log");
				File.AppendAllText(text, $"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");
				_logCallCount++;
				if (_logCallCount % 100 != 0)
				{
					return;
				}
				long length = new FileInfo(text).Length;
				if (length > 1048576)
				{
					string[] array = File.ReadAllLines(text);
					if (array.Length > 10000)
					{
						File.WriteAllLines(text, array.Skip(array.Length - 5000));
					}
				}
			}
			catch
			{
			}
		}
	}

	internal void LoadRotation()
	{
		try
		{
			string rotationPath = GetRotationPath();
			if (File.Exists(rotationPath))
			{
				string json = File.ReadAllText(rotationPath);
				Rotation = JsonSerializer.Deserialize<List<RotationAbility>>(json) ?? new List<RotationAbility>();
			}
			else
			{
				Rotation = new List<RotationAbility>();
			}
		}
		catch
		{
			if (Rotation == null)
			{
				Rotation = new List<RotationAbility>();
			}
		}
		if (Rotation == null)
		{
			Rotation = new List<RotationAbility>();
		}
	}

	internal void SaveRotation()
	{
		try
		{
			string rotationPath = GetRotationPath();
			string directoryName = Path.GetDirectoryName(rotationPath);
			if (!string.IsNullOrEmpty(directoryName) && !Directory.Exists(directoryName))
			{
				Directory.CreateDirectory(directoryName);
			}
			string contents = JsonSerializer.Serialize(Rotation, new JsonSerializerOptions
			{
				WriteIndented = true
			});
			RotationHelperPlugin.WriteAllTextAtomic(rotationPath, contents);
		}
		catch
		{
		}
	}

	internal void LoadNukeRotation()
	{
		try
		{
			string rotationPath = GetNukeRotationPath();
			if (File.Exists(rotationPath))
			{
				string json = File.ReadAllText(rotationPath);
				NukeRotation = JsonSerializer.Deserialize<List<RotationAbility>>(json) ?? new List<RotationAbility>();
			}
			else
			{
				NukeRotation = new List<RotationAbility>();
			}
		}
		catch
		{
			if (NukeRotation == null)
			{
				NukeRotation = new List<RotationAbility>();
			}
		}
		if (NukeRotation == null)
		{
			NukeRotation = new List<RotationAbility>();
		}
	}

	internal void SaveNukeRotation()
	{
		try
		{
			string rotationPath = GetNukeRotationPath();
			string directoryName = Path.GetDirectoryName(rotationPath);
			if (!string.IsNullOrEmpty(directoryName) && !Directory.Exists(directoryName))
			{
				Directory.CreateDirectory(directoryName);
			}
			string contents = JsonSerializer.Serialize(NukeRotation, new JsonSerializerOptions
			{
				WriteIndented = true
			});
			RotationHelperPlugin.WriteAllTextAtomic(rotationPath, contents);
		}
		catch
		{
		}
	}

	internal void LoadBuffOrder()
	{
		try
		{
			string buffPath = GetBuffPath();
			if (File.Exists(buffPath))
			{
				string json = File.ReadAllText(buffPath);
				BuffOrder = JsonSerializer.Deserialize<List<RotationAbility>>(json) ?? new List<RotationAbility>();
			}
			else
			{
				BuffOrder = new List<RotationAbility>();
			}
		}
		catch
		{
			if (BuffOrder == null)
			{
				BuffOrder = new List<RotationAbility>();
			}
		}
		if (BuffOrder == null)
		{
			BuffOrder = new List<RotationAbility>();
		}
		_buffLoopCastUtc.Clear();
	}

	internal void SaveBuffOrder()
	{
		try
		{
			string buffPath = GetBuffPath();
			string directoryName = Path.GetDirectoryName(buffPath);
			if (!string.IsNullOrEmpty(directoryName) && !Directory.Exists(directoryName))
			{
				Directory.CreateDirectory(directoryName);
			}
			string contents = JsonSerializer.Serialize(BuffOrder, new JsonSerializerOptions
			{
				WriteIndented = true
			});
			RotationHelperPlugin.WriteAllTextAtomic(buffPath, contents);
		}
		catch
		{
		}
	}

	internal void LoadEmergency()
	{
		try
		{
			string emergencyPath = GetEmergencyPath();
			if (File.Exists(emergencyPath))
			{
				string json = File.ReadAllText(emergencyPath);
				Emergency = JsonSerializer.Deserialize<List<RotationAbility>>(json) ?? new List<RotationAbility>();
			}
			else
			{
				Emergency = new List<RotationAbility>();
			}
		}
		catch
		{
			if (Emergency == null)
			{
				Emergency = new List<RotationAbility>();
			}
		}
		if (Emergency == null)
		{
			Emergency = new List<RotationAbility>();
		}
		foreach (RotationAbility item in Emergency)
		{
			if (string.IsNullOrEmpty(item.HealScope))
			{
				item.HealScope = "Both";
			}
		}
	}

	internal void SaveEmergency()
	{
		try
		{
			string emergencyPath = GetEmergencyPath();
			string directoryName = Path.GetDirectoryName(emergencyPath);
			if (!string.IsNullOrEmpty(directoryName) && !Directory.Exists(directoryName))
			{
				Directory.CreateDirectory(directoryName);
			}
			string contents = JsonSerializer.Serialize(Emergency, new JsonSerializerOptions
			{
				WriteIndented = true
			});
			RotationHelperPlugin.WriteAllTextAtomic(emergencyPath, contents);
		}
		catch
		{
		}
	}

	private string GetToggleBuffsPath()
	{
		string profileDir = GetProfileDir();
		if (profileDir != null)
		{
			return Path.Combine(profileDir, GetFileStem() + "-toggles.json");
		}
		return Path.Combine(_pluginFolder, "toggles.json");
	}

	internal void SaveToggleBuffs()
	{
		try
		{
			string contents = JsonSerializer.Serialize(ToggleBuffs, new JsonSerializerOptions
			{
				WriteIndented = true
			});
			string toggleBuffsPath = GetToggleBuffsPath();
			string directoryName = Path.GetDirectoryName(toggleBuffsPath);
			if (!string.IsNullOrEmpty(directoryName) && !Directory.Exists(directoryName))
			{
				Directory.CreateDirectory(directoryName);
			}
			RotationHelperPlugin.WriteAllTextAtomic(toggleBuffsPath, contents);
		}
		catch
		{
		}
	}

	internal void LoadToggleBuffs()
	{
		try
		{
			string path = GetToggleBuffsPath();
			if (File.Exists(path))
			{
				string json = File.ReadAllText(path);
				ToggleBuffs = JsonSerializer.Deserialize<List<RotationAbility>>(json) ?? new List<RotationAbility>();
			}
			else
			{
				ToggleBuffs = new List<RotationAbility>();
			}
		}
		catch
		{
			if (ToggleBuffs == null)
			{
				ToggleBuffs = new List<RotationAbility>();
			}
		}
		if (ToggleBuffs == null)
		{
			ToggleBuffs = new List<RotationAbility>();
		}
		foreach (RotationAbility toggleBuff in ToggleBuffs)
		{
			DiscoverToggleProperty(toggleBuff);
		}
		PreWarmToggleCacheAsync();
	}

	private async Task PreWarmToggleCacheAsync()
	{
		try
		{
			if (!(await GameCache.CheckAliveAsync()))
			{
				return;
			}
			foreach (RotationAbility a in ToggleBuffs)
			{
				if (!a.ReferenceDid.HasValue || a.ReferenceDid == 0)
				{
					continue;
				}
				uint did = a.ReferenceDid.Value;
				string name = await GameCache.FetchNameAsync(did);
				if (!string.IsNullOrEmpty(name))
				{
					if (name.StartsWith("Spell: ", StringComparison.OrdinalIgnoreCase))
					{
						name = name.Substring(7);
					}
					a.Name = name.Trim();
				}
				await ResolveToggleEffectDidAsync(did);
			}
		}
		catch (Exception ex)
		{
			Exception ex2 = ex;
			Exception ex3 = ex2;
			Exception ex4 = ex3;
			Log("Toggle cache pre-warm error: " + ex4.Message);
		}
	}

	private async Task<uint> ResolveToggleEffectDidAsync(uint actionDid)
	{
		try
		{
			uint cached = GameCache.GetCachedEffectDid(actionDid);
			if (cached != 0)
			{
				return cached;
			}
			IPropertyMaster propMaster = _gameDataProvider?.PropertyMaster;
			if (propMaster == null)
			{
				return 0u;
			}
			IPropertyCollection props = propMaster.GetPropertyCollection(actionDid);
			if (props == null)
			{
				return 0u;
			}
			foreach (IProperty property5 in props.Properties)
			{
				IProperty value = property5;
				if (!(value is IArrayProperty arr))
				{
					continue;
				}
				uint? spellDid = null;
				foreach (IProperty entry in arr.Properties)
				{
					if (!(entry is IPropertyCollection entryProps))
					{
						continue;
					}
					foreach (IProperty ep in entryProps.Properties)
					{
						value = ep;
						IUInt32Property u32 = value as IUInt32Property;
						if (u32 != null && u32.UInt32Value > 1879048192 && u32.UInt32Value < 1895825407)
						{
							spellDid = u32.UInt32Value;
							break;
						}
						value = ep;
						IInt32Property i32 = value as IInt32Property;
						if (i32 != null && i32.Int32Value > 1879048192 && i32.Int32Value < 1895825407)
						{
							spellDid = (uint)i32.Int32Value.Value;
							break;
						}
					}
					if (!spellDid.HasValue)
					{
						continue;
					}
					break;
				}
				if (!spellDid.HasValue)
				{
					continue;
				}
				IReadOnlyDictionary<int, IActiveEffect> effects = _gameDataProvider?.GetActiveEffects();
				if (effects == null)
				{
					continue;
				}
				foreach (KeyValuePair<int, IActiveEffect> item3 in effects)
				{
					uint effectDid = (uint)item3.Value.EffectDid;
					IPropertyCollection effectProps = propMaster.GetPropertyCollection(effectDid);
					if (effectProps == null)
					{
						continue;
					}
					foreach (IProperty property6 in effectProps.Properties)
					{
						value = property6;
						if (!(value is IArrayProperty effectArr))
						{
							continue;
						}
						foreach (IProperty entry2 in effectArr.Properties)
						{
							if (!(entry2 is IPropertyCollection entryProps2))
							{
								continue;
							}
							foreach (IProperty eep in entryProps2.Properties)
							{
								uint? modSpellDid = null;
								value = eep;
								IUInt32Property u33 = value as IUInt32Property;
								if (u33 != null && u33.UInt32Value == spellDid)
								{
									modSpellDid = u33.UInt32Value;
								}
								else
								{
									value = eep;
									IInt32Property i33 = value as IInt32Property;
									if (i33 != null && i33.Int32Value == (int?)spellDid.Value)
									{
										modSpellDid = (uint)i33.Int32Value.Value;
									}
								}
								if (modSpellDid.HasValue)
								{
									GameCache.CacheEffectDid(actionDid, effectDid);
									Log($"Resolved effect DID: action 0x{actionDid:X8} → spell 0x{spellDid:X8} → effect 0x{effectDid:X8}");
									return effectDid;
								}
							}
						}
					}
				}
			}
		}
		catch
		{
		}
		return 0u;
	}
}
public class StanceStatus
{
	public ToggledStanceConfig Config { get; set; }

	public bool IsActive { get; set; }

	public string CurrentValue { get; set; }

	public bool FiredThisZone { get; set; }
}
public class ToggledStanceConfig
{
	public string Name { get; set; }

	public uint ActionDid { get; set; }

	public uint CommandValue { get; set; }

	public uint PropertyDid { get; set; }

	public string ExpectedValue { get; set; }

	public bool Enabled { get; set; } = true;
}
