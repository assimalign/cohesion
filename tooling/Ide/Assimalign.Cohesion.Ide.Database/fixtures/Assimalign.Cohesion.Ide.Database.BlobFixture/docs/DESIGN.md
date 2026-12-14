# IDE Blob fixture design

The VS Code integration launcher starts one fixture per test run. It passes an
isolated database directory. The Blob builder declares the `uploads` database with
its Schema-owned `archive` container. A session creates the ad hoc `files` container
before the fixture binds a Blob server to an ephemeral loopback port. The launcher
puts that endpoint in the isolated VS Code profile.

```mermaid
sequenceDiagram
    participant Launcher
    participant Fixture
    participant Shell
    Launcher->>Fixture: Start with temporary database path
    Fixture-->>Launcher: READY and loopback port
    Launcher->>Shell: Start with Blob connection settings
    Shell->>Fixture: Blob commands over TCP through the IDE host
    Launcher->>Fixture: STOP on stdin
```

A line or EOF on stdin exits the fixture and disposes the server and engine.
The launcher removes the temporary database directory after the process exits.
