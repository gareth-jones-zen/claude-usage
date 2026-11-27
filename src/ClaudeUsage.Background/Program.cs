// claude-usage-background.exe: no window, ever. What the scheduled task runs (`run`); its log is the settings' log_file.
return ClaudeUsage.Cli.Run(args, new ClaudeUsage.CliHost { Out = TextWriter.Null, Err = TextWriter.Null });
