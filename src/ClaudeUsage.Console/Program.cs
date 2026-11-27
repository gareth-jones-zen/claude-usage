// claude-usage.exe. Output is Unicode to a console and UTF-8 when redirected (see ConsoleText).
return ClaudeUsage.Cli.Run(args, new ClaudeUsage.CliHost { Out = WinBackground.ConsoleText.Out, Err = WinBackground.ConsoleText.Error });
