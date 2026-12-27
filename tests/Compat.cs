// Smoke-test the rewritten libraries on .NET Framework without initializing a Unity player.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using KopiLua;
using GameAchievements;
using Newtonsoft.Json;

public class Compat
{
    public int Field;
    public string Text { get; set; }
    public Dictionary<string, List<int>> Map { get; set; }
    public DateTime? Stamp;

    static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    static void DisplayClock()
    {
        var clock = Assembly.Load("Assembly-CSharp").GetType("SHGUIclock", true);
        var read = clock.GetMethod("ReadDisplayTime", BindingFlags.Static | BindingFlags.NonPublic);
        string original = Environment.GetEnvironmentVariable("RADICAL_FIXED_DT");
        try
        {
            Environment.SetEnvironmentVariable("RADICAL_FIXED_DT", "1");
            Check((DateTime)read.Invoke(null, null) == new DateTime(2000, 1, 1, 12, 0, 0), "fixed replay display time");
            Environment.SetEnvironmentVariable("RADICAL_FIXED_DT", null);
            DateTime live = (DateTime)read.Invoke(null, null);
            Check(Math.Abs((live - DateTime.Now).TotalSeconds) < 2, "live display time");
        }
        finally { Environment.SetEnvironmentVariable("RADICAL_FIXED_DT", original); }
    }

    static void JsonRoundTrip()
    {
        var src = new Compat { Field = -3, Text = "Test \u263a \n",
                               Map = new Dictionary<string, List<int>> { { "key", new List<int> { 3, 8 } } } };
        var dst = NetwonsoftJsonConvert.DeserializeObject<Compat>(NetwonsoftJsonConvert.SerializeObject(src));
        Check(dst.Field == src.Field && dst.Text == src.Text && !dst.Stamp.HasValue &&
              dst.Map["key"].Count == 2 && dst.Map["key"][1] == 8, "embedded JSON round trip");
        Check(!new Newtonsoft.Json.Serialization.DefaultContractResolver().DynamicCodeGeneration, "no dynamic code");
    }

    static void ProgressRoundTrip()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        // Avoid Unity component construction and any access to a real profile.
        var manager = (AchievementsManager)System.Runtime.Serialization.FormatterServices
            .GetUninitializedObject(typeof(AchievementsManager));
        var achievements = new Dictionary<AchievementID, AchievementState>();
        var stats = new Dictionary<UserStatID, UserStatState>();
        var type = manager.GetType();
        type.GetField("mAchievementStates", flags).SetValue(manager, achievements);
        type.GetField("mUserStatsStates", flags).SetValue(manager, stats);
        var dirty = type.GetField("mDirty", flags);
        dirty.SetValue(manager, true);
        string empty = manager.OnBeforeSerialze();
        var blank = global::JsonSerializer.Deserialize<AchievementStatesSerializableList>(empty);
        Check(empty.Contains("\"mAchievementsList\":[]") && empty.Contains("\"mUserStatList\":[]") &&
              ((List<AchievementState>)blank).Count == 0 && ((List<UserStatState>)blank).Count == 0,
              "empty offline progression lists");
        var achievement = new AchievementState((AchievementID)3) { Progress = 15 };
        achievements.Add(achievement.ID, achievement);
        var stat = new UserStatState((UserStatID)7, null, "42");
        stats.Add(stat.ID, stat);
        dirty.SetValue(manager, true);
        string json = manager.OnBeforeSerialze();
        Check(json.Contains("\"mMeta\":\"\"") && json.Contains("\"m_Value\":\"42\"") &&
              !json.Contains("Definition") && !json.Contains("Progress"), "Unity progress fields only");
        var saved = global::JsonSerializer.Deserialize<AchievementStatesSerializableList>(json);
        List<AchievementState> a = saved;
        List<UserStatState> s = saved;
        Check(a.Count == 1 && a[0].ID == achievement.ID && a[0].Progress == 15 &&
              s.Count == 1 && s[0].ID == stat.ID && s[0].ValueRaw == "42", "populated offline progress");

        const string value = "embedded \"mMeta\":null, newline\n";
        stats[stat.ID] = new UserStatState(stat.ID, null, value);
        stats.Add((UserStatID)8, new UserStatState((UserStatID)8, null, (string)null));
        dirty.SetValue(manager, true);
        s = global::JsonSerializer.Deserialize<AchievementStatesSerializableList>(manager.OnBeforeSerialze());
        Check(s.Count == 2 && s.Exists(x => x.ID == stat.ID && x.ValueRaw == value) &&
              s.Exists(x => x.ID == (UserStatID)8 && x.ValueRaw == ""), "escaped and null progress strings");
    }

    static void LuaRoundTrip()
    {
        var vm = Lua.luaL_newstate();
        var data = new List<char>();
        Check(Lua.luaL_loadstring(vm, "local function f(x) return 41.25 + x end return f(0.75)") == 0, "Lua source");
        int status = Lua.lua_dump(vm, delegate(Lua.lua_State state, Lua.CharPtr ptr, uint size, object ctx) {
            for (uint i = 0; i < size; ++i) data.Add(ptr[i]);
            return 0;
        }, null);
        Check(status == 0 && data.Count > 12, "Lua bytecode export");
        Check(Lua.lua_pcall(vm, 0, 1, 0) == 0 && Lua.lua_tonumber(vm, -1) == 42, "Lua source result");
        Lua.lua_settop(vm, 0);
        uint length = (uint)data.Count;
        data.Add('\0');
        Check(Lua.luaL_loadbuffer(vm, data.ToArray(), length, "test") == 0 &&
              Lua.lua_pcall(vm, 0, 1, 0) == 0 && Lua.lua_tonumber(vm, -1) == 42, "Lua bytecode result");
    }

    public static int PlusOne(int n) { return n + 1; }

    static void StringHelpers()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var variants = Assembly.Load("Assembly-CSharp").GetType("PejAiAnimator+AnimationVariants", true);
        var seed = variants.GetMethod("SceneNameSeed", flags);
        // Offline Unity 2020.3.24f1 Mono, including odd lengths and a surrogate pair.
        string[] names = { "", "A", "AB", "Test", "A\u03a9\u263a", "A\U0001f642B",
                           "CezaryAddictIntro_P", "CezaryDarkAlley_P", "madCorridor" };
        int[] expected = { 371857150, 372029405, -331290873, -871204762, 1784916762, 515702824,
                           -1948070412, 1070492880, -627700506 };
        for (int i = 0; i < names.Length; ++i)
            Check((int)seed.Invoke(null, new object[] { names[i] }) == expected[i], "scene name seed " + i);

        var copy = Assembly.Load("Assembly-CSharp").GetType("FrameStatsExtensions.StringFormatEx")
                           .GetMethod("CopyBufferToString", flags);
        object[] args = { "abcde".ToCharArray(), 2, "....", '_' };
        copy.Invoke(null, args);
        Check((string)args[2] == "ab__", "fixed-width padding");
        args[1] = 5;
        copy.Invoke(null, args);
        Check((string)args[2] == "abcd", "fixed-width truncation");

        var convert = Assembly.Load("LineBreaker").GetType("Topten.RichTextKit.Utils.Utf32Utils")
                              .GetMethod("ToUtf32", flags, null, new[] { typeof(string) }, null);
        var codes = (int[])convert.Invoke(null, new object[] { "A\U0001F642\ud800B\udc00" });
        Check(codes.Length == 5 && codes[0] == 65 && codes[1] == 0x1f642 && codes[2] == 0xfffd &&
              codes[3] == 66 && codes[4] == 0xfffd, "UTF-32 pairs and lone surrogates");
    }

    static void TrophiesBridge()
    {
        AchievementID[] mapped = {
            AchievementID.ACH_KILL_KATANA_100,
            AchievementID.ACH_THROW_KATANA_2,
            AchievementID.ACH_KILL_PISTOL_100,
            AchievementID.ACH_KILL_SHOTGUN_100,
            AchievementID.ACH_KILL_RIFLE_100,
            AchievementID.ACH_KILL_MELEE_100,
            AchievementID.ACH_HEADSHOTS_100,
            AchievementID.ACH_KILL_ENDLESS_1001,
            AchievementID.ACH_SHOTGUN_SHOT_3,
            AchievementID.ACH_BULLET_SHOT,
            AchievementID.ACH_BULLET_CUT,
            AchievementID.ACH_RIFLE_SHOOT_3,
            AchievementID.ACH_JUMP_KILL,
            AchievementID.ACH_GET_BACK,
            AchievementID.ACH_HALL_OF_FAME,
            AchievementID.ACH_ALL_ENDLESS,
            AchievementID.ACH_GAME_COMPLETED,
            AchievementID.ACH_HACKING_READ,
            AchievementID.ACH_SECRETS_FOUND,
            AchievementID.ACH_SUBWAY,
            AchievementID.ACH_APPS,
            AchievementID.ACH_HERCULES,
            AchievementID.ACH_RED_STANDARD,
            AchievementID.ACH_RED_RT,
        };
        for (int i = 0; i < mapped.Length; ++i)
            Check(SHCompat.VitaTrophies.MapAchievementId(mapped[i]) == i + 1, "trophy map " + mapped[i]);
        Check(SHCompat.VitaTrophies.MapAchievementId(AchievementID.ACH_REPLAY_UPLOADED) == -1,
              "omit ACH_REPLAY_UPLOADED");
        Check(SHCompat.VitaTrophies.MapAchievementId(AchievementID.ACH_HALLOWEEN) == -1,
              "omit ACH_HALLOWEEN");
        Check(SHCompat.VitaTrophies.MapAchievementId((AchievementID)255) == -1,
              "omit unknown achievement ID");

        // On .NET Framework without Radical icalls, all bridge entry points stay safe and never throw.
        Check(!SHCompat.VitaTrophies.Available(), "trophy icall unavailable on desktop .NET");
        Check(!SHCompat.VitaTrophies.Unlock(AchievementID.ACH_SUBWAY), "trophy Unlock safe without icalls");
        Check(!SHCompat.VitaTrophies.Unlock(0), "trophy Unlock rejects platinum id 0");
        Check(!SHCompat.VitaTrophies.Unlock(-1), "trophy Unlock rejects negative id");

        var asm = Assembly.Load("Assembly-CSharp");
        var mgrType = asm.GetType("SteamSystemAchievements", false) ?? asm.GetType("GOGSystemAchievements", false);
        Check(mgrType != null, "SteamSystemAchievements or GOGSystemAchievements exists");
        var mgr = (ISystemAchievementsManager)Activator.CreateInstance(mgrType);
        var achieved = new AchievementState(AchievementID.ACH_SUBWAY) { Achieved = true };
        var online = new AchievementState(AchievementID.ACH_SUBWAY);
        var synced = mgr.SyncWithLocalState(achieved, online, null);
        Check(synced.ID == AchievementID.ACH_SUBWAY && synced.Achieved,
              "repaired SyncWithLocalState preserves local state and invokes bridge cleanly");
        var unachieved = new AchievementState(AchievementID.ACH_BULLET_SHOT);
        var syncedUnachieved = mgr.SyncWithLocalState(unachieved, online, null);
        Check(syncedUnachieved.ID == AchievementID.ACH_BULLET_SHOT && !syncedUnachieved.Achieved,
              "repaired SyncWithLocalState preserves unachieved state");

        AchievementID callbackId = (AchievementID)255;
        bool callbackOk = false;
        mgr.OnAchievementStateChanged(
            achieved, null, AchievementStateChangeType.Achieve,
            delegate(AchievementID id, AchievementResult res) {
                callbackId = id;
                callbackOk = (bool)res;
            });
        Check(callbackId == AchievementID.ACH_SUBWAY && callbackOk,
              "repaired OnAchievementStateChanged invokes callback and bridge cleanly");
        mgr.OnAchievementStateChanged(unachieved, null, AchievementStateChangeType.Progress, null);
        mgr.OnAchievementStateChanged(achieved, null, AchievementStateChangeType.Reset, null);
    }

    static void Main()
    {
        // Inspect the repaired IL without invoking the analytics library or starting Unity.
        var analytics = Assembly.Load("Assembly-CSharp").GetType("GameSight", true);
        foreach (string name in new[] { "Init", "Update", "PostGameLaunch" })
        {
            var method = analytics.GetMethod(name, BindingFlags.Static | BindingFlags.Instance |
                                                   BindingFlags.Public | BindingFlags.NonPublic);
            byte[] body = method.GetMethodBody().GetILAsByteArray();
            Check(body.Length == 1 && body[0] == OpCodes.Ret.Value, "offline GameSight." + name);
        }
        DisplayClock();
        StringHelpers();
        JsonRoundTrip();
        ProgressRoundTrip();
        TrophiesBridge();
        LuaRoundTrip();
        using (var lua = new LuaInterface.Lua())
        {
            var imports = lua.DoString("return type(luanet.import_type('System.String')), " +
                                       "type(luanet.import_type('System.Math')), type(luanet.import_type('System.MissingProbeType'))");
            Check((string)imports[0] == "userdata" && (string)imports[1] == "userdata" && (string)imports[2] == "nil",
                  "Lua core assembly lookup");
            lua["k"] = 3;
            lua.RegisterFunction("plus", null, typeof(Compat).GetMethod("PlusOne"));
            lua.DoString("function test(x) return plus(x)+k end");
            Check(Convert.ToInt32(lua.GetFunction("test").Call(4)[0]) == 8, "Lua calls a registered C# function");
        }
    }
}
