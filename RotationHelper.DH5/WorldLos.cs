using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using VoK.Sdk;
using VoK.Sdk.Common;
using VoK.Sdk.Dat;
using VoK.Sdk.Properties;
using VoK.Sdk.Ddo;

namespace RotationHelper;

// Reads the DDO client map files (client_cell_<region>.dat) and rebuilds the
// solid geometry of a landblock (terrain plus placed walls, pillars and other
// objects). A straight line from the player to a monster that crosses a solid
// triangle is blocked by a wall or object. Loading is done on a background
// thread; until a block is ready the check answers "unknown" (not blocked).
internal static class WorldLos
{
	public enum LineResult
	{
		Clear,
		Blocked,
		Unknown
	}

	private readonly struct Tri
	{
		public readonly Vector3 A;
		public readonly Vector3 B;
		public readonly Vector3 C;
		public readonly float MinX;
		public readonly float MaxX;
		public readonly float MinY;
		public readonly float MaxY;
		public readonly float MinZ;
		public readonly float MaxZ;

		public Tri(Vector3 a, Vector3 b, Vector3 c)
		{
			A = a;
			B = b;
			C = c;
			MinX = MathF.Min(a.X, MathF.Min(b.X, c.X));
			MaxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
			MinY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y));
			MaxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
			MinZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
			MaxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
		}
	}

	private sealed class Block
	{
		public readonly Tri[] Walls;
		// Up-facing surfaces (ground, stairs, walkways). A line that comes
		// from below and passes through one of them hits the underside of a
		// floor, so it must count as blocked too.
		public readonly Tri[] Floors;
		// True when part of the block (terrain or placed objects) failed to
		// load. A partial block must not report a line as clear.
		public readonly bool Partial;
		public readonly float MinX, MaxX, MinY, MaxY, MinZ, MaxZ;
		public Block(Tri[] walls, Tri[] floors, bool partial = false)
		{
			Walls = walls ?? Array.Empty<Tri>();
			Floors = floors ?? Array.Empty<Tri>();
			Partial = partial;
			float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
			float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
			for (int i = 0; i < Walls.Length; i++)
			{
				Tri t = Walls[i];
				if (t.MinX < minX) minX = t.MinX;
				if (t.MinY < minY) minY = t.MinY;
				if (t.MinZ < minZ) minZ = t.MinZ;
				if (t.MaxX > maxX) maxX = t.MaxX;
				if (t.MaxY > maxY) maxY = t.MaxY;
				if (t.MaxZ > maxZ) maxZ = t.MaxZ;
			}
			for (int i = 0; i < Floors.Length; i++)
			{
				Tri t = Floors[i];
				if (t.MinX < minX) minX = t.MinX;
				if (t.MinY < minY) minY = t.MinY;
				if (t.MinZ < minZ) minZ = t.MinZ;
				if (t.MaxX > maxX) maxX = t.MaxX;
				if (t.MaxY > maxY) maxY = t.MaxY;
				if (t.MaxZ > maxZ) maxZ = t.MaxZ;
			}
			MinX = minX; MinY = minY; MinZ = minZ;
			MaxX = maxX; MaxY = maxY; MaxZ = maxZ;
		}
	}

	private sealed class PhysData
	{
		public Vector3[] V = Array.Empty<Vector3>();
		public ushort[] I = Array.Empty<ushort>();
	}

	private sealed class GeoLoader
	{
		private readonly string _folder;
		private readonly Dictionary<string, IDatFile> _dats = new Dictionary<string, IDatFile>(StringComparer.OrdinalIgnoreCase);
		private readonly Dictionary<string, HashSet<uint>> _ids = new Dictionary<string, HashSet<uint>>(StringComparer.OrdinalIgnoreCase);
		private readonly Dictionary<uint, uint?> _setupByVis = new Dictionary<uint, uint?>();
		private readonly Dictionary<uint, uint?> _physBySetup = new Dictionary<uint, uint?>();
		private readonly Dictionary<uint, PhysData> _physById = new Dictionary<uint, PhysData>();
		private readonly Dictionary<uint, (Vector3 min, Vector3 max)?> _boxBySetup = new Dictionary<uint, (Vector3, Vector3)?>();
		private IPropertyMaster _pm;

		public GeoLoader(string folder) { _folder = folder; }

		private IPropertyMaster PropertyMaster()
		{
			return _pm ?? (_pm = PropertyMasterFactory.GetPropertyMaster((GameId)3, _folder));
		}

		private IDatFile Dat(string name)
		{
			if (_dats.TryGetValue(name, out IDatFile value)) return value;
			string path = Path.Combine(_folder, name);
			if (!File.Exists(path)) return null;
			value = DatFactory.LoadDatFile(path);
			_dats[name] = value;
			_ids[name] = new HashSet<uint>(value.FileList.Select(f => f.Id));
			return value;
		}

		private bool Has(string name, uint id)
		{
			return Dat(name) != null && _ids[name].Contains(id);
		}

		private static uint DataDid(byte region, byte x, byte y)
		{
			return (uint)(int.MinValue | (region << 16) | (x << 8) | y);
		}

		public static uint InfoDid(byte region, byte x, byte y)
		{
			return DataDid(region, x, y) | 0x200000u;
		}

		private IDatFile DatFor(uint id, byte region)
		{
			string[] order = (id >> 24) switch
			{
				128u => new string[1] { "client_cell_" + region + ".dat" },
				71u => new string[2] { "client_gamelogic.dat", "client_general.dat" },
				_ => new string[3] { "client_general.dat", "client_gamelogic.dat", "client_mesh.dat" }
			};
			foreach (string name in order)
			{
				if (Has(name, id)) return Dat(name);
			}
			return null;
		}

		private byte[] Bytes(uint id, byte region)
		{
			IDatFile dat = DatFor(id, region);
			if (dat == null) return null;
			try { return dat.GetFileContents(id); }
			catch { return null; }
		}

		// Loads terrain and placed static entities for one landblock. Result is in
		// world coordinates (landblock origin added) and contains solid triangles only.
		public Tri[] LoadWalls(byte region, byte x, byte y, out Tri[] floors, out string note)
		{
			note = "";
			floors = Array.Empty<Tri>();
			if (Dat("client_cell_" + region + ".dat") == null)
			{
				note = "no client_cell_" + region + ".dat";
				return Array.Empty<Tri>();
			}
			List<Tri> tris = new List<Tri>(4096);
			List<Tri> floorsList = new List<Tri>(1024);
			Vector3 origin = new Vector3(x * 160f, y * 160f, 0f);
			try { LoadTerrain(region, x, y, origin, tris, floorsList); }
			catch (Exception ex) { note = "terrain: " + ex.GetType().Name; }
			try { LoadEntities(region, x, y, origin, tris, floorsList); }
			catch (Exception ex) { note = (note.Length > 0 ? note + "; " : "") + "info: " + ex.GetType().Name; }
			floors = floorsList.ToArray();
			return tris.ToArray();
		}

		// Flat surfaces (normal nearly vertical) are floors/ground, whichever way
		// the mesh winding faces. They are kept apart because they only block a
		// line that comes from below.
		private static void AddTri(List<Tri> tris, List<Tri> floors, Vector3 a, Vector3 b, Vector3 c)
		{
			Vector3 n = Vector3.Cross(b - a, c - a);
			float len = n.Length();
			if (len <= 1e-6f) return;
			if (MathF.Abs(n.Z) / len > 0.68f) floors.Add(new Tri(a, b, c));
			else tris.Add(new Tri(a, b, c));
		}

		private void LoadTerrain(byte region, byte x, byte y, Vector3 origin, List<Tri> tris, List<Tri> floors)
		{
			byte[] data = Bytes(DataDid(region, x, y), region);
			if (data == null || data.Length < 16) return;
			using BinaryReader br = new BinaryReader(new MemoryStream(data));
			br.ReadUInt32();
			br.ReadUInt32();
			br.ReadUInt32();
			int num = (int)br.ReadUInt32();
			int side = (int)Math.Round(Math.Sqrt(num));
			if (side < 2 || side * side != num || 16 + num * 2 > data.Length) return;
			ushort[] hm = new ushort[num];
			for (int i = 0; i < num; i++) hm[i] = br.ReadUInt16();
			float step = 160f / (side - 1);
			for (int j = 0; j < side - 1; j++)
			{
				for (int k = 0; k < side - 1; k++)
				{
					Vector3 a = V(k, j);
					Vector3 b = V(k + 1, j);
					Vector3 c = V(k + 1, j + 1);
					Vector3 d = V(k, j + 1);
					AddTri(tris, floors, a, b, c);
					AddTri(tris, floors, a, c, d);
				}
			}
			Vector3 V(int cx, int cy)
			{
				return origin + new Vector3(cx * step, cy * step, hm[cx * side + cy] * 0.030517578f);
			}
		}

		private void LoadEntities(byte region, byte x, byte y, Vector3 origin, List<Tri> tris, List<Tri> floors)
		{
			IDatFile dat = Dat("client_cell_" + region + ".dat");
			uint infoId = InfoDid(region, x, y);
			if (dat == null || !Has("client_cell_" + region + ".dat", infoId)) return;
			LandblockInfo info = LandblockInfo.Load(dat, PropertyMaster(), infoId);
			if (info?.Entities == null) return;
			foreach (EntityDesc entity in info.Entities)
			{
				if ((int)entity.EntityType.GetValueOrDefault() != 1 || (entity.VisualDescId ?? 0) == 0) continue;
				uint? setupId = SetupIdFor(entity.VisualDescId.Value, region);
				if (!setupId.HasValue) continue;
				Vector3 offset = origin + (entity.Offset ?? Vector3.Zero);
				Quaternion rot = entity.Rotation ?? Quaternion.Identity;
				Vector3 scale = entity.Scale ?? Vector3.One;
				uint? physId = PhysIdFor(setupId.Value, region);
				PhysData phys = (physId.GetValueOrDefault() != 0) ? Phys(physId.Value, region) : null;
				if (phys == null || phys.I.Length < 3)
				{
					var box = BoxFor(setupId.Value, region);
					if (box.HasValue)
					{
						AddBox(tris, floors, box.Value.min * scale, box.Value.max * scale, rot, offset);
					}
					continue;
				}
				for (int i = 0; i + 2 < phys.I.Length; i += 3)
				{
					int i0 = phys.I[i], i1 = phys.I[i + 1], i2 = phys.I[i + 2];
					if (i0 < phys.V.Length && i1 < phys.V.Length && i2 < phys.V.Length)
					{
						AddTri(tris, floors,
							Vector3.Transform(phys.V[i0] * scale, rot) + offset,
							Vector3.Transform(phys.V[i1] * scale, rot) + offset,
							Vector3.Transform(phys.V[i2] * scale, rot) + offset);
					}
				}
			}
		}

		private uint? SetupIdFor(uint visId, byte region)
		{
			if (_setupByVis.TryGetValue(visId, out uint? value)) return value;
			uint? num = null;
			IDatFile dat = DatFor(visId, region);
			if (dat != null)
			{
				byte[] data = null;
				try { data = dat.GetFileContents(visId); }
				catch { }
				if (data != null)
				{
					try
					{
						VisualDesc vd = VisualDesc.LoadVisualDescription(dat, visId);
						AppearanceInfo ai = vd.AppearanceInfo;
						uint? s = ai?.SetupDid;
						if (!s.HasValue || s.GetValueOrDefault() == 0)
						{
							List<AppearanceInfo> infos = vd.SetupInfos;
							if (infos != null && infos.Count > 0) s = infos[0].SetupDid;
						}
						if ((s ?? 0) != 0) num = s;
					}
					catch { }
					if (!num.HasValue)
					{
						num = ScanForId(data, 31, 8, false, region) ?? ScanForId(data, 4, 8, false, region);
					}
				}
			}
			if (num.HasValue && num.Value >> 24 == 31)
			{
				byte[] data2 = Bytes(num.Value, region);
				if (data2 != null)
				{
					num = ScanForId(data2, 4, 8, true, region) ?? ScanForId(data2, 4, 8, false, region) ?? num;
				}
			}
			if (num.HasValue && num.Value >> 24 != 4) num = null;
			_setupByVis[visId] = num;
			return num;
		}

		private uint? PhysIdFor(uint setupId, byte region)
		{
			if (_physBySetup.TryGetValue(setupId, out uint? value)) return value;
			uint? num = null;
			IDatFile dat = DatFor(setupId, region);
			if (dat != null)
			{
				try
				{
					Setup setup = Setup.Load(dat, setupId, PropertyMaster());
					if (setup.PhysicsMeshId != 0) num = setup.PhysicsMeshId;
				}
				catch { }
				if (!num.HasValue)
				{
					byte[] data = null;
					try { data = dat.GetFileContents(setupId); }
					catch { }
					if (data != null)
					{
						num = ScanForId(data, 102, 4, true, region) ?? ScanForId(data, 102, 4, false, region);
					}
				}
			}
			_physBySetup[setupId] = num;
			return num;
		}

		private (Vector3 min, Vector3 max)? BoxFor(uint setupId, byte region)
		{
			if (_boxBySetup.TryGetValue(setupId, out var value)) return value;
			(Vector3 min, Vector3 max)? result = null;
			IDatFile dat = DatFor(setupId, region);
			if (dat != null)
			{
				try
				{
					BoundingBox box = Setup.Load(dat, setupId, PropertyMaster()).BoundingBox;
					if (box != null)
					{
						Vector3 size = box.Max - box.Min;
						if (size.X > 0.05f && size.Y > 0.05f && size.Z > 0.05f && size.X < 400f && size.Y < 400f && size.Z < 400f)
						{
							result = (box.Min, box.Max);
						}
					}
				}
				catch { }
			}
			_boxBySetup[setupId] = result;
			return result;
		}

		private static void AddBox(List<Tri> tris, List<Tri> floors, Vector3 lo, Vector3 hi, Quaternion rot, Vector3 off)
		{
			Vector3 V(float px, float py, float pz) => Vector3.Transform(new Vector3(px, py, pz), rot) + off;
			Vector3 a = V(lo.X, lo.Y, lo.Z);
			Vector3 b = V(hi.X, lo.Y, lo.Z);
			Vector3 c = V(lo.X, hi.Y, lo.Z);
			Vector3 d = V(hi.X, hi.Y, lo.Z);
			Vector3 e = V(lo.X, lo.Y, hi.Z);
			Vector3 f = V(hi.X, lo.Y, hi.Z);
			Vector3 g = V(lo.X, hi.Y, hi.Z);
			Vector3 h = V(hi.X, hi.Y, hi.Z);
			AddTri(tris, floors, e, f, h); AddTri(tris, floors, e, h, g);
			AddTri(tris, floors, a, d, b); AddTri(tris, floors, a, c, d);
			AddTri(tris, floors, a, b, f); AddTri(tris, floors, a, f, e);
			AddTri(tris, floors, c, h, d); AddTri(tris, floors, c, g, h);
			AddTri(tris, floors, a, e, g); AddTri(tris, floors, a, g, c);
			AddTri(tris, floors, b, d, h); AddTri(tris, floors, b, h, f);
		}

		private PhysData Phys(uint id, byte region)
		{
			if (_physById.TryGetValue(id, out PhysData cached)) return cached;
			PhysData result = null;
			byte[] data = Bytes(id, region);
			if (data != null)
			{
				foreach (bool flag in new bool[2] { true, false })
				{
					try
					{
						using BinaryReader br = new BinaryReader(new MemoryStream(data));
						if (br.ReadUInt32() != id) br.BaseStream.Position = 0L;
						PhysicsMesh mesh = new PhysicsMesh(id, br, flag);
						if (mesh.Vertices == null || mesh.Vertices.Count <= 0) continue;
						if (mesh.Triangles != null && mesh.Triangles.Count > 0)
						{
							ushort[] idx = new ushort[mesh.Triangles.Count * 3];
							for (int j = 0; j < mesh.Triangles.Count; j++)
							{
								Triangle t = mesh.Triangles[j];
								idx[j * 3] = t.a1;
								idx[j * 3 + 1] = t.a2;
								idx[j * 3 + 2] = t.a3;
							}
							result = new PhysData { V = mesh.Vertices.ToArray(), I = idx };
							break;
						}
					}
					catch { }
				}
			}
			_physById[id] = result;
			return result;
		}

		private uint? ScanForId(byte[] bytes, byte prefix, int from, bool aligned, byte region)
		{
			int step = aligned ? 4 : 1;
			for (int i = from; i + 4 <= bytes.Length; i += step)
			{
				if (bytes[i + 3] == prefix)
				{
					uint id = BitConverter.ToUInt32(bytes, i);
					if (DatFor(id, region) != null) return id;
				}
			}
			return null;
		}
	}

	private static GeoLoader _loader;
	private static string _folder;
	private static Action<string> _log;
	private static readonly ConcurrentDictionary<uint, Block> _ready = new ConcurrentDictionary<uint, Block>();
	private static readonly ConcurrentDictionary<uint, byte> _loading = new ConcurrentDictionary<uint, byte>();
	private static readonly ConcurrentQueue<uint> _queue = new ConcurrentQueue<uint>();
	private static bool _initTried;
	private static int _workerState;
	private static int _blockSeq;
	// Which rule of the wall check returned Blocked on the last call.
	public static string LastRule = "";

	private static uint Key(byte region, byte x, byte y)
	{
		return (uint)((region << 16) | (x << 8) | y);
	}

	// Must be called once before any check. Returns false when client data is unavailable.
	public static bool Init(IDdoGameDataProvider provider, Action<string> log)
	{
		string folder = null;
		try { folder = provider?.ClientFolder; } catch { }
		return InitFolder(folder, log);
	}

	public static bool InitFolder(string folder, Action<string> log)
	{
		if (_loader != null) return true;
		if (_initTried) return false;
		_initTried = true;
		if (string.IsNullOrWhiteSpace(folder) || !File.Exists(Path.Combine(folder, "client_cell_1.dat")))
		{
			log?.Invoke("LOS: client map files not found (folder '" + folder + "') - wall check off");
			_loader = null;
			_folder = null;
			if (!string.IsNullOrEmpty(folder)) _folder = folder;
			return false;
		}
		_log = log;
		_folder = folder;
		_loader = new GeoLoader(folder);
		if (Interlocked.CompareExchange(ref _workerState, 1, 0) == 0)
		{
			Thread t = new Thread(WorkerLoop) { IsBackground = true, Name = "RotationHelperMapGeometry" };
			t.Start();
		}
		log?.Invoke("LOS: wall check on, client files at " + folder);
		return true;
	}

	private static void Enqueue(byte region, byte x, byte y)
	{
		if (_loader == null) return;
		uint key = Key(region, x, y);
		if (_ready.ContainsKey(key)) return;
		if (_loading.TryAdd(key, 1)) _queue.Enqueue(key);
	}

	private static void WorkerLoop()
	{
		while (true)
		{
			try
			{
				if (!_queue.TryDequeue(out uint key))
				{
					Thread.Sleep(50);
					continue;
				}
				_loading.TryRemove(key, out _);
				if (_ready.ContainsKey(key)) continue;
				byte region = (byte)((key >> 16) & 0xFF);
				byte x = (byte)((key >> 8) & 0xFF);
				byte y = (byte)(key & 0xFF);
				try
				{
					Tri[] walls = _loader.LoadWalls(region, x, y, out Tri[] floorTris, out string note);
					bool partial = note.IndexOf("info:", StringComparison.Ordinal) >= 0 || note.IndexOf("terrain:", StringComparison.Ordinal) >= 0;
					_ready[key] = new Block(walls, floorTris, partial);
					if (partial)
					{
						_log?.Invoke($"LOS: landblock {region}/{x}/{y} loaded with errors ({note}), walls={walls.Length}");
					}
					else if (walls.Length == 0 && floorTris.Length == 0)
					{
						_log?.Invoke($"LOS: landblock {region}/{x}/{y} has no solid geometry ({note})");
					}
				}
				catch (Exception ex)
				{
					_ready[key] = new Block(Array.Empty<Tri>(), Array.Empty<Tri>(), true);
					_log?.Invoke($"LOS: landblock {region}/{x}/{y} failed: {ex.GetType().Name}: {ex.Message}");
				}
				int count = Interlocked.Increment(ref _blockSeq);
				if (count == 1 || count % 20 == 0)
				{
					_log?.Invoke($"LOS: geometry cached {_ready.Count} landblock(s), {count} loaded this session");
				}
			}
			catch
			{
				Thread.Sleep(100);
			}
		}
	}

	// Returns the hit position along the segment (0..1), or -1 when it misses.
	private static float SegmentHitT(Vector3 p, Vector3 q, Tri t)
	{
		float dMinX = MathF.Min(p.X, q.X) - 0.02f, dMaxX = MathF.Max(p.X, q.X) + 0.02f;
		if (t.MaxX < dMinX || t.MinX > dMaxX) return -1f;
		float dMinY = MathF.Min(p.Y, q.Y) - 0.02f, dMaxY = MathF.Max(p.Y, q.Y) + 0.02f;
		if (t.MaxY < dMinY || t.MinY > dMaxY) return -1f;
		float dMinZ = MathF.Min(p.Z, q.Z) - 0.02f, dMaxZ = MathF.Max(p.Z, q.Z) + 0.02f;
		if (t.MaxZ < dMinZ || t.MinZ > dMaxZ) return -1f;
		Vector3 d = q - p;
		Vector3 e1 = t.B - t.A;
		Vector3 e2 = t.C - t.A;
		Vector3 h = Vector3.Cross(d, e2);
		float det = Vector3.Dot(e1, h);
		if (MathF.Abs(det) < 1e-7f) return -1f;
		float inv = 1f / det;
		Vector3 s = p - t.A;
		float u = Vector3.Dot(s, h) * inv;
		if (u < -1e-4f || u > 1.0001f) return -1f;
		Vector3 qv = Vector3.Cross(s, e1);
		float v = Vector3.Dot(d, qv) * inv;
		if (v < -1e-4f || u + v > 1.0001f) return -1f;
		float dist = Vector3.Dot(e2, qv) * inv;
		return (dist > 0.001f && dist < 0.999f) ? dist : -1f;
	}

	private static bool SegmentHits(Vector3 p, Vector3 q, Tri t)
	{
		return SegmentHitT(p, q, t) >= 0f;
	}

	// True when the segment runs clearly under a raised floor (walkway, balcony,
	// ramp) and comes out above it again on the far side of that floor. A line
	// that only grazes a stair or ramp surface is not counted, so shooting up
	// stairs stays allowed.
	private static bool SegmentCrossesFloorFromBelow(Vector3 p, Vector3 q, Tri t)
	{
		Vector3 n = Vector3.Cross(t.B - t.A, t.C - t.A);
		float nLen = n.Length();
		if (nLen < 1e-6f) return false;
		// Only level surfaces (raised walkways, balconies) count. Ramps,
		// stairs and tilted arch stones must not block shots: their plane
		// cannot be extended safely to the far end of the line.
		if (MathF.Abs(n.Z) / nLen < 0.95f) return false;
		if (n.Z <= 0f) n = -n;
		float dp = Vector3.Dot(p - t.A, n);
		float dq = Vector3.Dot(q - t.A, n);
		if (dp > 0f || dq < 0f) return false;
		// Quick reject against the triangle box.
		if (MathF.Min(p.X, q.X) > t.MaxX || MathF.Max(p.X, q.X) < t.MinX) return false;
		if (MathF.Min(p.Y, q.Y) > t.MaxY || MathF.Max(p.Y, q.Y) < t.MinY) return false;
		// Clip the segment (seen from above) against the triangle in XY.
		float ex1 = t.B.X - t.A.X, ey1 = t.B.Y - t.A.Y;
		float ex2 = t.C.X - t.B.X, ey2 = t.C.Y - t.B.Y;
		float ex3 = t.A.X - t.C.X, ey3 = t.A.Y - t.C.Y;
		float s = ex1 * (t.C.Y - t.A.Y) - ey1 * (t.C.X - t.A.X);
		if (MathF.Abs(s) < 1e-6f) return false;
		float u0 = 0f, u1 = 1f;
		if (!ClipEdge(p, q, t.A.X, t.A.Y, ex1, ey1, s, ref u0, ref u1)) return false;
		if (!ClipEdge(p, q, t.B.X, t.B.Y, ex2, ey2, s, ref u0, ref u1)) return false;
		if (!ClipEdge(p, q, t.C.X, t.C.Y, ex3, ey3, s, ref u0, ref u1)) return false;
		if (u0 >= u1) return false;
		Vector3 d = q - p;
		float cP = Vector3.Dot(p - t.A, n);
		float cD = Vector3.Dot(d, n);
		float depth0 = cP + cD * u0;
		float depth1 = cP + cD * u1;
		float depthMid = cP + cD * ((u0 + u1) * 0.5f);
		float minDepth = MathF.Min(depth0, MathF.Min(depth1, depthMid));
		// The line must be well below the floor surface while over its
		// footprint (0.8u) and must end above the floor plane. On a level
		// surface that means the line goes under the walkway edge and comes
		// out on top of the walkway: it runs through the solid floor.
		return minDepth < -0.8f && dq > 0f;
	}

	// Clips the 2D interval [u0,u1] to the half plane left of edge (ex,ey) from
	// (sx,sy); s is twice the signed area of the triangle (keeps the sign).
	private static bool ClipEdge(Vector3 p, Vector3 q, float sx, float sy, float ex, float ey, float s, ref float u0, ref float u1)
	{
		float ox = p.X - sx, oy = p.Y - sy;
		float dx = q.X - p.X, dy = q.Y - p.Y;
		float f0 = s * (ex * oy - ey * ox);
		float f1 = s * (ex * (oy + dy) - ey * (ox + dx));
		if (f0 < 0f && f1 < 0f) return false;
		if (f0 >= 0f && f1 >= 0f) return true;
		float u = f0 / (f0 - f1);
		if (f0 >= 0f) u1 = MathF.Min(u1, u);
		else u0 = MathF.Max(u0, u);
		return u0 <= u1;
	}

	// Half width of the passage a line needs at a wall crossing. Real doorways
	// and arches are about 4u wide; gaps narrower than two of these are seams
	// between wall pieces that the game does not let a shot through.
	private const float PassageHalfWidth = 1.1f;
	private const float PassageMaxTDelta = 0.03f;

	// A prop mesh at the target's own spot (mob huddled against a bookcase,
	// cage bars or rock) must not block a shot at the mob: the game lets the
	// arrow reach the body. Wall hits this close to the target end are ignored.
	// The same holds at the player's own spot: when the chest point starts
	// inside a prop or mesh edge (debris, platform, shelf the player stands
	// in), the hit is at the very start of the line and must not block.
	private const float TargetEndIgnore = 0.8f;
	private const float PlayerEndIgnore = 0.4f;

	private static bool NearTargetEnd(Vector3 p, Vector3 q, float t)
	{
		float hx = p.X + (q.X - p.X) * t;
		float hy = p.Y + (q.Y - p.Y) * t;
		float hz = p.Z + (q.Z - p.Z) * t;
		float dx = hx - q.X;
		float dy = hy - q.Y;
		float dz = hz - q.Z;
		if (dx * dx + dy * dy + dz * dz <= TargetEndIgnore * TargetEndIgnore) return true;
		dx = hx - p.X;
		dy = hy - p.Y;
		dz = hz - p.Z;
		return dx * dx + dy * dy + dz * dz <= PlayerEndIgnore * PlayerEndIgnore;
	}

	private static float FirstWallHitT(Block block, Vector3 p, Vector3 q, IReadOnlyList<Vector3> openDoors)
	{
		float best = -1f;
		Tri[] walls = block.Walls;
		for (int i = 0; i < walls.Length; i++)
		{
			float hit = SegmentHitT(p, q, walls[i]);
			if (hit >= 0f && (best < 0f || hit < best))
			{
				if (NearOpenDoor(walls[i], openDoors)) continue;
				if (NearTargetEnd(p, q, hit)) continue;
				best = hit;
			}
		}
		return best;
	}

	// The static map mesh still holds the door leaves in their closed place
	// after the door swings open. Wall pieces this close to a door that the
	// game reports open must not block the shot.
	private const float OpenDoorRadiusXy = 2.0f;
	private const float OpenDoorUp = 4.2f;
	private const float OpenDoorDown = 1.2f;

	private static bool NearOpenDoor(Tri t, IReadOnlyList<Vector3> openDoors)
	{
		if (openDoors == null || openDoors.Count == 0) return false;
		for (int i = 0; i < openDoors.Count; i++)
		{
			Vector3 d = openDoors[i];
			if (t.MaxZ < d.Z - OpenDoorDown || t.MinZ > d.Z + OpenDoorUp) continue;
			float cx = Math.Clamp(d.X, t.MinX, t.MaxX);
			float cy = Math.Clamp(d.Y, t.MinY, t.MaxY);
			float ddx = d.X - cx;
			float ddy = d.Y - cy;
			if (ddx * ddx + ddy * ddy <= OpenDoorRadiusXy * OpenDoorRadiusXy) return true;
		}
		return false;
	}

	private static bool BlockHasWallBetween(Block block, Vector3 p, Vector3 q, IReadOnlyList<Vector3> openDoors)
	{
		Tri[] walls = block.Walls;
		for (int i = 0; i < walls.Length; i++)
		{
			float hit = SegmentHitT(p, q, walls[i]);
			if (hit >= 0f)
			{
				if (NearOpenDoor(walls[i], openDoors)) continue;
				if (NearTargetEnd(p, q, hit)) continue;
				LastRule = "wall t=" + hit.ToString("F2");
				return true;
			}
		}
		// The straight line is clear, but it may squeeze through a slit between
		// two wall pieces. Probe the line parallel to itself on both sides: if
		// walls close in at the same spot, the gap is too narrow to see through.
		float dx = q.X - p.X;
		float dy = q.Y - p.Y;
		float len2d = MathF.Sqrt(dx * dx + dy * dy);
		if (len2d > 0.001f && walls.Length > 0)
		{
			float px = -dy / len2d * PassageHalfWidth;
			float py = dx / len2d * PassageHalfWidth;
			Vector3 pl = new Vector3(p.X + px, p.Y + py, p.Z);
			Vector3 ql = new Vector3(q.X + px, q.Y + py, q.Z);
			Vector3 pr = new Vector3(p.X - px, p.Y - py, p.Z);
			Vector3 qr = new Vector3(q.X - px, q.Y - py, q.Z);
			float tl = FirstWallHitT(block, pl, ql, openDoors);
			if (tl >= 0.02f && tl <= 0.98f)
			{
				float tr = FirstWallHitT(block, pr, qr, openDoors);
				if (tr >= 0.02f && tr <= 0.98f && MathF.Abs(tl - tr) <= PassageMaxTDelta)
				{
					LastRule = "gap";
					return true;
				}
			}
		}
		// A tilted ground piece (hill slope, mound, rock top) can hide a target
		// that stands on top of it: the straight line runs under the surface
		// over the crest for several units. Count how much of the line is under
		// any tilted floor; a short dip can be a seam between mesh pieces.
		float segLen = Vector3.Distance(p, q);
		float underLen = 0f;
		Tri[] floors = block.Floors;
		for (int i = 0; i < floors.Length; i++)
		{
			if (SegmentCrossesFloorFromBelow(p, q, floors[i])) { LastRule = "floor"; return true; }
			underLen += SegmentUnderTiltedLength(p, q, floors[i], segLen);
			if (underLen > TerrainUnderLimit) { LastRule = "under " + underLen.ToString("F1"); return true; }
		}
		return false;
	}

	// Length of the segment that runs below this floor piece by more than
	// TerrainUnderDepth. Ground slopes are gentle (the hill in the mist area
	// is under 10 degrees), so level and tilted surfaces both count.
	// Only longer lines count: a short line to a mob nearby can dip under a
	// small bump or rock edge in rough cave floors, and that mob is still in
	// plain view and can be shot.
	private const float TerrainUnderDepth = 0.3f;
	private const float TerrainUnderMaxDepth = 1.2f;
	private const float TerrainUnderLimit = 1.5f;
	private const float TerrainUnderMinLine = 10f;

	private static float SegmentUnderTiltedLength(Vector3 p, Vector3 q, Tri t, float segLen)
	{
		if (segLen < TerrainUnderMinLine) return 0f;
		Vector3 n = Vector3.Cross(t.B - t.A, t.C - t.A);
		float nLen = n.Length();
		if (nLen < 1e-6f) return 0f;
		float upness = MathF.Abs(n.Z) / nLen;
		if (upness < 0.15f) return 0f;
		if (MathF.Min(p.X, q.X) > t.MaxX || MathF.Max(p.X, q.X) < t.MinX) return 0f;
		if (MathF.Min(p.Y, q.Y) > t.MaxY || MathF.Max(p.Y, q.Y) < t.MinY) return 0f;
		float ex1 = t.B.X - t.A.X, ey1 = t.B.Y - t.A.Y;
		float ex2 = t.C.X - t.B.X, ey2 = t.C.Y - t.B.Y;
		float ex3 = t.A.X - t.C.X, ey3 = t.A.Y - t.C.Y;
		float s = ex1 * (t.C.Y - t.A.Y) - ey1 * (t.C.X - t.A.X);
		if (MathF.Abs(s) < 1e-6f) return 0f;
		float u0 = 0f, u1 = 1f;
		if (!ClipEdge(p, q, t.A.X, t.A.Y, ex1, ey1, s, ref u0, ref u1)) return 0f;
		if (!ClipEdge(p, q, t.B.X, t.B.Y, ex2, ey2, s, ref u0, ref u1)) return 0f;
		if (!ClipEdge(p, q, t.C.X, t.C.Y, ex3, ey3, s, ref u0, ref u1)) return 0f;
		if (u0 >= u1) return 0f;
		// If the target end of the line is inside this floor piece and sits
		// below the surface there (mob feet inside the floor, a body standing
		// on a ramp, a boss whose position is under the floor), the line is not
		// going under a hill: it just ends a little below the floor plane.
		// Such a shortfall must not block the shot.
		if (u1 >= 0.999f)
		{
			float endPlaneZ = t.A.Z - (n.X * (q.X - t.A.X) + n.Y * (q.Y - t.A.Y)) / n.Z;
			if (endPlaneZ - q.Z > TerrainUnderDepth) return 0f;
		}
		// Do not measure near the ends of the line: only the middle stretch
		// under terrain counts (a hill crest between player and target).
		float duHead = MathF.Min(0.5f / segLen, 0.25f);
		float duTail = MathF.Min(1.5f / segLen, 0.35f);
		u0 = MathF.Max(u0, duHead);
		u1 = MathF.Min(u1, 1f - duTail);
		if (u0 >= u1) return 0f;
		const int samples = 4;
		int under = 0;
		for (int k = 0; k < samples; k++)
		{
			float u = u0 + (u1 - u0) * (k + 0.5f) / samples;
			float x = p.X + (q.X - p.X) * u;
			float y = p.Y + (q.Y - p.Y) * u;
			float z = p.Z + (q.Z - p.Z) * u;
			float planeZ = t.A.Z - (n.X * (x - t.A.X) + n.Y * (y - t.A.Y)) / n.Z;
			float depth = planeZ - z;
			if (depth > TerrainUnderDepth && depth < TerrainUnderMaxDepth)
			{
				under++;
			}
		}
		return segLen * (u1 - u0) * ((float)under / samples);
	}

	// True when the segment p-q enters the axis-aligned box (slab test).
	private static bool SegmentTouchesBox(Vector3 p, Vector3 q, Block b)
	{
		float t0 = 0f, t1 = 1f;
		if (!Slab(p.X, q.X - p.X, b.MinX, b.MaxX, ref t0, ref t1)) return false;
		if (!Slab(p.Y, q.Y - p.Y, b.MinY, b.MaxY, ref t0, ref t1)) return false;
		if (!Slab(p.Z, q.Z - p.Z, b.MinZ, b.MaxZ, ref t0, ref t1)) return false;
		return true;
	}

	private static bool Slab(float start, float dir, float min, float max, ref float t0, ref float t1)
	{
		if (MathF.Abs(dir) < 1e-6f)
		{
			return start >= min && start <= max;
		}
		float a = (min - start) / dir;
		float b = (max - start) / dir;
		if (a > b) { float tmp = a; a = b; b = tmp; }
		if (a > t0) t0 = a;
		if (b < t1) t1 = b;
		return t0 <= t1;
	}

	private static byte ClampBlock(float world)
	{
		int v = (int)MathF.Floor(world / 160f);
		if (v < 0) return 0;
		if (v > 255) return 255;
		return (byte)v;
	}

	// Queues a block and its 8 neighbours. Empty blocks load fast, and this
	// finds the block that really holds the geometry even when the game's
	// landblock number is offset from the geometry grid.
	private static void EnqueueAround(byte region, byte x, byte y)
	{
		for (int dx = -1; dx <= 1; dx++)
		{
			int nx = x + dx;
			if (nx < 0 || nx > 255) continue;
			for (int dy = -1; dy <= 1; dy++)
			{
				int ny = y + dy;
				if (ny < 0 || ny > 255) continue;
				Enqueue(region, (byte)nx, (byte)ny);
			}
		}
	}

	// Tests the straight line between two world points against every map
	// block that is already loaded, whatever its landblock number is. The
	// game's Location landblock numbers do not always match the block that
	// holds the geometry, so the block numbers only decide which blocks to
	// load, not which blocks to test. Answers Unknown when no loaded block
	// covers the line yet; the requested blocks are queued in that case.
	public static LineResult CheckTerrain(Vector3 from, Vector3 to, byte region, byte bx, byte by, byte tx, byte ty, IReadOnlyList<Vector3> openDoors = null)
	{
		LastRule = "";
		if (_loader == null)
		{
			return LineResult.Unknown;
		}
		float len = Vector3.Distance(from, to);
		if (len < 0.5f) return LineResult.Clear;
		// Chest height line so the check ignores things lying on the floor.
		Vector3 p = new Vector3(from.X, from.Y, from.Z + 1.2f);
		Vector3 q = new Vector3(to.X, to.Y, to.Z + 1.1f);
		// Every map block the line passes near is needed for a clear answer.
		// Placed geometry can be stored in a block next to the one that holds
		// the world position, so each cell along the line adds its 8 neighbours.
		HashSet<uint> needed = new HashSet<uint>();
		int steps = Math.Max(1, (int)MathF.Ceiling(len / 40f));
		for (int i = 0; i <= steps; i++)
		{
			float u = (float)i / steps;
			AddNeeded(needed, region, ClampBlock(from.X + (to.X - from.X) * u), ClampBlock(from.Y + (to.Y - from.Y) * u));
		}
		// Blocks named by the game's landblock numbers are queued too: the
		// numbers do not always match the geometry grid.
		AddNeeded(needed, region, bx, by);
		AddNeeded(needed, region, tx, ty);
		bool allReady = true;
		bool partial = false;
		foreach (uint key in needed)
		{
			if (_ready.TryGetValue(key, out Block blk))
			{
				if (blk != null && blk.Partial) partial = true;
				continue;
			}
			allReady = false;
			Enqueue(region, (byte)((key >> 8) & 0xFF), (byte)(key & 0xFF));
		}
		foreach (KeyValuePair<uint, Block> kv in _ready)
		{
			if (((byte)(kv.Key >> 16) & 0xFF) != region) continue;
			Block b = kv.Value;
			if (b == null || (b.Walls.Length == 0 && b.Floors.Length == 0)) continue;
			if (!SegmentTouchesBox(p, q, b)) continue;
			if (BlockHasWallBetween(b, p, q, openDoors)) return LineResult.Blocked;
		}
		if (!allReady || partial) return LineResult.Unknown;
		return LineResult.Clear;
	}

	private static void AddNeeded(HashSet<uint> needed, byte region, byte x, byte y)
	{
		for (int dx = -1; dx <= 1; dx++)
		{
			int nx = x + dx;
			if (nx < 0 || nx > 255) continue;
			for (int dy = -1; dy <= 1; dy++)
			{
				int ny = y + dy;
				if (ny < 0 || ny > 255) continue;
				needed.Add(Key(region, (byte)nx, (byte)ny));
			}
		}
	}

	// True when the map geometry is available at all (client files were found).
	public static bool Enabled => _loader != null;
}
