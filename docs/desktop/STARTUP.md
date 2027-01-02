# Starting Verba Desktop 0.8.13

For the Windows release, extract the full portable ZIP and open Verba.exe directly. The candidate folder names in the historical M93 test notes apply only to development builds.

While the window shows Starting, Verba checks local model files and device metadata and prepares the tray menu without displaying an icon. Recording and meeting reminders are unavailable. Status requests may report HOST_STARTING. Wait for the window to become interactive before reviewing devices and language. Readiness does not guarantee that the selected language pack is installed.

Initialization has a 45-second budget. A startup error blocks recording. A frozen window can display the error only after its dispatcher runs again. Once ready, the three-second UI watchdog remains active. A latched fault requires an explicit close and reopen. No session starts or resumes automatically.

Keep in tray and suggestions are optional for each run. A possible meeting reminder is based on simultaneous audio activity and can be mistaken. Review participant permission and device scope before starting. System audio includes other apps and notifications on the selected output. Use Stop when finished.

The startup tests used simulated devices and a suppressed tray icon. Actual Explorer behavior, cold-start latency and foreground activation can vary.
