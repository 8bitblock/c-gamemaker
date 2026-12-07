extends SceneTree


func _initialize():
	call_deferred("start_trial")


func start_trial():
	var trial = load(OS.get_environment("TRAINER_YOMI_TRIAL").replace("\\", "/"))
	if not trial or not trial.can_instance():
		printerr("Could not load the combat trial.")
		quit(1)
		return
	get_root().add_child(trial.new())
	if not current_scene:
		var error = change_scene(ProjectSettings.get_setting("application/run/main_scene"))
		if error != OK:
			printerr("Could not start the stock game scene.")
			quit(1)
