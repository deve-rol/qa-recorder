using QARecorder.SelfTest;

// Self-check of the recording core and of the application logic. Runs on any OS:
//   ./windows/scripts/dotnet.sh run --project windows/src/RecorderSelfTest
var failures = await CoreSelfTest.RunAsync(args);
failures += await AppSelfTest.RunAsync();
return failures == 0 ? 0 : 1;
