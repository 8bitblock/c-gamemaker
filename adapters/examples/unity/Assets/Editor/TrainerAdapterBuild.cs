using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class TrainerAdapterBuild
{
    public static void Build()
    {
        string[] args=Environment.GetCommandLineArgs();int option=Array.IndexOf(args,"-trainerOutput");
        if(option<0||option+1>=args.Length)throw new ArgumentException("-trainerOutput is required.");
        string output=args[option+1];Directory.CreateDirectory(Path.GetDirectoryName(output));
        var scene=EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects,NewSceneMode.Single);
        new GameObject("Adapter example").AddComponent<TrainerAdapterExample>();EditorSceneManager.SaveScene(scene,"Assets/AdapterExample.unity");
        PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone,ScriptingImplementation.IL2CPP);
        PlayerSettings.SetApiCompatibilityLevel(BuildTargetGroup.Standalone,ApiCompatibilityLevel.NET_Standard);
        var report=BuildPipeline.BuildPlayer(new BuildPlayerOptions{scenes=new[]{"Assets/AdapterExample.unity"},locationPathName=output,target=BuildTarget.StandaloneWindows64,options=BuildOptions.None});
        if(report.summary.result!=BuildResult.Succeeded)throw new InvalidOperationException("Unity IL2CPP sample build failed: "+report.summary.result);
    }
}
