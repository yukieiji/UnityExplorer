using UnityEngine.SceneManagement;

#nullable enable

namespace UnityExplorer.ObjectExplorer;

public static class SceneHandler
{
    /// <summary>The currently inspected Scene.</summary>
    public static Scene? SelectedScene
    {
        get => selectedScene;
        internal set
        {
            if (selectedScene.HasValue && selectedScene == value)
            {
                return;
            }
            if (!value.HasValue)
            {
                return;
            }
            selectedScene = value;
            OnInspectedSceneChanged?.Invoke(selectedScene.Value);
        }
    }
    private static Scene? selectedScene;

    /// <summary>The GameObjects in the currently inspected scene.</summary>
    public static IEnumerable<GameObject> CurrentRootObjects { get; private set; } = [];

    /// <summary>All currently loaded Scenes.</summary>
    public static List<Scene> LoadedScenes { get; private set; } = [];

    /// <summary>The names of all scenes in the build settings, if they could be retrieved.</summary>
    public static List<string> AllSceneNames { get; private set; } = [];

    /// <summary>Invoked when the currently inspected Scene changes. The argument is the new scene.</summary>
    public static event Action<Scene>? OnInspectedSceneChanged;

    /// <summary>Invoked whenever the list of currently loaded Scenes changes. The argument contains all loaded scenes after the change.</summary>
    public static event Action<List<Scene>>? OnLoadedScenesUpdated;

    /// <summary>Generally will be 2, unless DontDestroyExists == false, then this will be 1.</summary>
    internal static int DefaultSceneCount => 1 + (DontDestroyExists ? 1 : 0);

    /// <summary>Whether or not we are currently inspecting the "HideAndDontSave" asset scene.</summary>
    public static bool InspectingAssetScene => SelectedScene.HasValue && GetSceneHandleInt(SelectedScene.Value) == -1;

    /// <summary>Whether or not we successfully retrieved the names of the scenes in the build settings.</summary>
    public static bool WasAbleToGetScenesInBuild { get; private set; }

    /// <summary>Whether or not the "DontDestroyOnLoad" scene exists in this game.</summary>
    public static bool DontDestroyExists { get; private set; }

    private const string dontDestroyName = "DontDestroyOnLoad";

    // Cached Scene & SceneHandle reflection members for Unity <6.3 (int) and Unity 6.3+ (SceneHandle) compatibility
    private static bool s_reflectionInitialized;
    private static PropertyInfo? s_handleProp;
    private static FieldInfo? s_mHandleField;
    private static PropertyInfo? s_mHandleProp;
    private static Type? s_handleType;
    private static MethodInfo? s_toIntMethod;
    private static MethodInfo? s_fromIntMethod;
    private static MethodInfo? s_getRawDataMethod;
    private static MethodInfo? s_fromRawDataMethod;

    private static Scene? s_dontDestroyScene;
    private static int s_dontDestroyHandle = -12;
    private static Scene? s_assetScene;

    private static void InitSceneReflection()
    {
        if (s_reflectionInitialized)
            return;

        s_reflectionInitialized = true;

        try
        {
            Type sceneType = typeof(Scene);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            s_handleProp = sceneType.GetProperty("handle", flags);
            s_mHandleField = sceneType.GetField("m_Handle", flags);
            s_mHandleProp = sceneType.GetProperty("m_Handle", flags);

            s_handleType = s_mHandleField?.FieldType ?? s_mHandleProp?.PropertyType ?? s_handleProp?.PropertyType;

            if (s_handleType != null && s_handleType != typeof(int))
            {
                const BindingFlags staticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo[] methods = s_handleType.GetMethods(staticFlags);

                foreach (MethodInfo m in methods)
                {
                    if (m.Name is not ("op_Implicit" or "op_Explicit"))
                        continue;

                    ParameterInfo[] parameters = m.GetParameters();
                    if (parameters.Length != 1)
                        continue;

                    if (m.ReturnType == typeof(int) && parameters[0].ParameterType == s_handleType)
                        s_toIntMethod ??= m;
                    else if (m.ReturnType == s_handleType && parameters[0].ParameterType == typeof(int))
                        s_fromIntMethod ??= m;
                }

                s_getRawDataMethod = s_handleType.GetMethod("GetRawData", flags, null, Type.EmptyTypes, null);
                s_fromRawDataMethod = s_handleType.GetMethod("FromRawData", staticFlags, null, [typeof(ulong)], null);
            }
        }
        catch (Exception ex)
        {
            ExplorerCore.LogWarning($"Exception initializing SceneHandle reflection helpers: {ex}");
        }
    }

    /// <summary>
    /// Safely reads the integer handle of a Scene across both pre-6.3 (int) and Unity 6.3+ (SceneHandle).
    /// </summary>
    public static int GetSceneHandleInt(Scene scene)
    {
        InitSceneReflection();

        try
        {
            object? raw = null;
            if (s_handleProp != null)
                raw = s_handleProp.GetValue(scene);
            else if (s_mHandleField != null)
                raw = s_mHandleField.GetValue(scene);
            else if (s_mHandleProp != null)
                raw = s_mHandleProp.GetValue(scene);

            if (raw == null)
                return 0;

            if (raw is int intVal)
                return intVal;

            if (s_toIntMethod != null)
                return (int)s_toIntMethod.Invoke(null, [raw])!;

            if (s_getRawDataMethod != null)
            {
                object? rawData = s_getRawDataMethod.Invoke(raw, null);
                if (rawData is ulong ul)
                    return unchecked((int)ul);
                if (rawData is int i)
                    return i;
            }

            return raw.GetHashCode();
        }
        catch
        {
            return 0;
        }
    }

    private static object? CreateSceneHandleObject(int value, Type targetType)
    {
        InitSceneReflection();

        if (targetType == typeof(int))
            return value;

        if (targetType == s_handleType && s_fromIntMethod != null)
            return s_fromIntMethod.Invoke(null, [value]);

        // Search implicit/explicit operator from int -> targetType
        const BindingFlags staticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (MethodInfo m in targetType.GetMethods(staticFlags))
        {
            if (m.Name is not ("op_Implicit" or "op_Explicit"))
                continue;

            ParameterInfo[] p = m.GetParameters();
            if (p.Length == 1 && p[0].ParameterType == typeof(int) && m.ReturnType == targetType)
                return m.Invoke(null, [value]);
        }

        if (targetType == s_handleType && s_fromRawDataMethod != null)
            return s_fromRawDataMethod.Invoke(null, [unchecked((ulong)(uint)value)]);

        // Last-resort: construct struct and populate its underlying int/EntityId field
        try
        {
            object boxed = Activator.CreateInstance(targetType)!;
            const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (FieldInfo f in targetType.GetFields(instFlags))
            {
                if (f.FieldType == typeof(int))
                {
                    f.SetValue(boxed, value);
                    return boxed;
                }
                if (f.FieldType.IsValueType && !f.FieldType.IsPrimitive)
                {
                    object? nested = CreateSceneHandleObject(value, f.FieldType);
                    if (nested != null)
                    {
                        f.SetValue(boxed, nested);
                        return boxed;
                    }
                }
            }
            return boxed;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Safely constructs a Scene struct with the specified handle across pre-6.3 and Unity 6.3+.
    /// </summary>
    public static Scene CreateSceneWithHandle(int rawHandle)
    {
        InitSceneReflection();

        try
        {
            object boxed = default(Scene);

            if (s_mHandleField != null)
            {
                object? converted = CreateSceneHandleObject(rawHandle, s_mHandleField.FieldType);
                if (converted != null)
                    s_mHandleField.SetValue(boxed, converted);
                return (Scene)boxed;
            }

            if (s_mHandleProp != null && s_mHandleProp.CanWrite)
            {
                object? converted = CreateSceneHandleObject(rawHandle, s_mHandleProp.PropertyType);
                if (converted != null)
                    s_mHandleProp.SetValue(boxed, converted);
                return (Scene)boxed;
            }

            // Fallback: try internal Scene(int / SceneHandle) constructor
            const BindingFlags ctorFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (ConstructorInfo ctor in typeof(Scene).GetConstructors(ctorFlags))
            {
                ParameterInfo[] p = ctor.GetParameters();
                if (p.Length == 1)
                {
                    object? converted = CreateSceneHandleObject(rawHandle, p[0].ParameterType);
                    if (converted != null)
                        return (Scene)ctor.Invoke([converted]);
                }
            }
        }
        catch (Exception ex)
        {
            ExplorerCore.LogWarning($"Exception creating Scene with handle {rawHandle}: {ex}");
        }

        return default;
    }

    internal static void Init()
    {
        InitSceneReflection();
        s_assetScene = CreateSceneWithHandle(-1);

        // 1. Primary (most reliable & version-agnostic): read DontDestroyOnLoad directly from UniversalUI.CanvasRoot
        try
        {
            GameObject? canvasRoot = UniverseLib.UI.UniversalUI.CanvasRoot;
            if (canvasRoot != null)
            {
                Scene canvasScene = canvasRoot.scene;
                if (canvasScene.IsValid() && canvasScene.name == dontDestroyName)
                {
                    s_dontDestroyScene = canvasScene;
                    s_dontDestroyHandle = GetSceneHandleInt(canvasScene);
                    DontDestroyExists = true;
                }
            }
        }
        catch (Exception ex)
        {
            ExplorerCore.LogWarning($"Unable to detect DontDestroyOnLoad scene via CanvasRoot: {ex.Message}");
        }

        // 2. Fallback: Check via Scene.GetNameInternal (supporting both int and Unity 6.3 SceneHandle)
        if (!DontDestroyExists)
        {
            try
            {
                Type sceneType = ReflectionUtility.GetTypeByName("UnityEngine.SceneManagement.Scene")
                    ?? throw new Exception("This version of Unity does not ship with the 'Scene' class, or it was not unstripped.");

                MethodInfo method = sceneType.GetMethod("GetNameInternal", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                    ?? throw new Exception("Scene.GetNameInternal method was not found.");

                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length != 1)
                {
                    throw new Exception($"Unexpected Scene.GetNameInternal parameter count: {parameters.Length}");
                }

                object? handleArg = CreateSceneHandleObject(-12, parameters[0].ParameterType);
                string? sceneName = (string?)method.Invoke(null, [handleArg]);
                if (string.IsNullOrEmpty(sceneName))
                {
                    throw new Exception("Scene.GetNameInternal returned null for DontDestroyOnLoad scene.");
                }

                DontDestroyExists = sceneName == dontDestroyName;
                if (DontDestroyExists)
                {
                    s_dontDestroyHandle = -12;
                    s_dontDestroyScene = CreateSceneWithHandle(-12);
                }
            }
            catch (Exception ex)
            {
                ExplorerCore.LogWarning($"Unable to check for existence of DontDestroyOnLoad scene via Scene.GetNameInternal: {ex.Message}");
                try
                {
                    ExplorerCore.LogWarning("Falling back to checking loaded scenes for DontDestroyOnLoad via SceneManager.GetAllScenes().");
                    foreach (Scene s in SceneManager.GetAllScenes())
                    {
                        if (s.name == dontDestroyName)
                        {
                            s_dontDestroyScene = s;
                            s_dontDestroyHandle = GetSceneHandleInt(s);
                            DontDestroyExists = true;
                            break;
                        }
                    }
                }
                catch (Exception fallbackEx)
                {
                    ExplorerCore.LogWarning($"Fallback SceneManager.GetAllScenes() also failed: {fallbackEx.Message}");
                }
            }
        }

        // Try to get all scenes in the build settings. This may not work.
        try
        {
            Type sceneUtil = ReflectionUtility.GetTypeByName("UnityEngine.SceneManagement.SceneUtility")
                ?? throw new Exception("This version of Unity does not ship with the 'SceneUtility' class, or it was not unstripped.");

            MethodInfo? method = sceneUtil.GetMethod("GetScenePathByBuildIndex", ReflectionUtility.FLAGS);
            int sceneCount = SceneManager.sceneCountInBuildSettings;
            for (int i = 0; i < sceneCount; i++)
            {
                string? scenePath = (string?)method?.Invoke(null, [i]);
                if (string.IsNullOrEmpty(scenePath))
                {
                    continue;
                }
                AllSceneNames.Add(scenePath!);
            }

            WasAbleToGetScenesInBuild = true;
        }
        catch (Exception ex)
        {
            WasAbleToGetScenesInBuild = false;
            ExplorerCore.LogWarning($"Unable to generate list of all Scenes in the build: {ex.Message}");
        }
    }

    internal static void Update()
    {
        // Inspected scene will exist if it's DontDestroyOnLoad or HideAndDontSave
        int selectedHandle = SelectedScene.HasValue ? GetSceneHandleInt(SelectedScene.Value) : 0;
        bool inspectedExists =
            SelectedScene.HasValue
            && ((DontDestroyExists && selectedHandle == s_dontDestroyHandle)
                || selectedHandle == -1);

        LoadedScenes.Clear();

        for (int i = 0; i < SceneManager.sceneCount; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);
            if (scene == default || !scene.isLoaded || !scene.IsValid())
            {
                continue;
            }

            // If we have not yet confirmed inspectedExists, check if this scene is our currently inspected one.
            if (!inspectedExists && scene == SelectedScene)
            {
                inspectedExists = true;
            }

            LoadedScenes.Add(scene);
        }

        if (DontDestroyExists)
        {
            LoadedScenes.Add(s_dontDestroyScene ?? CreateSceneWithHandle(s_dontDestroyHandle));
        }
        LoadedScenes.Add(s_assetScene ?? CreateSceneWithHandle(-1));

        // Default to first scene if none selected or previous selection no longer exists.
        if (!inspectedExists && LoadedScenes.Count > 0)
        {
            SelectedScene = LoadedScenes[0];
        }

        // Notify on the list changing at all
        OnLoadedScenesUpdated?.Invoke(LoadedScenes);

        // Finally, update the root objects list.
        if (SelectedScene.HasValue && SelectedScene.Value.IsValid())
        {
            try
            {
                CurrentRootObjects = RuntimeHelper.GetRootGameObjects(SelectedScene.Value);
            }
            catch (Exception ex)
            {
                ExplorerCore.LogWarning($"Exception getting root GameObjects for scene '{SelectedScene.Value.name}': {ex.Message}");
                CurrentRootObjects = [];
            }
        }
        else
        {
            UnityEngine.Object[] allObjects = RuntimeHelper.FindObjectsOfTypeAll(typeof(GameObject));
            List<GameObject> objects = [];
            foreach (UnityEngine.Object obj in allObjects)
            {
                GameObject? go = obj.TryCast<GameObject>();
                if (go != null &&
                    go.transform != null &&
                    go.transform.parent == null &&
                    !go.scene.IsValid())
                {
                    objects.Add(go);
                }
            }
            CurrentRootObjects = objects;
        }
    }
}