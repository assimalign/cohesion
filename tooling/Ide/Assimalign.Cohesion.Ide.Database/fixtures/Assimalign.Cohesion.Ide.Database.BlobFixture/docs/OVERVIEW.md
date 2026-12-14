# IDE Blob fixture

This test executable serves a real Blob database for the VS Code integration suite.
The suite exercises picker uploads, conflict decisions, list refresh and dropped
files through the same TCP connection as the production extension. Run it as part
of `npm run test:e2e` in `extensions/VisualStudioCode`.
