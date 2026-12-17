# tools (test fixtures)

Copies of the few files from the ITCC server's tool registry that the agent's tests check the agent against: the standard
script header every tool runs inside (`_lib/header.ps1`) and the definitions (`tool.json`, and one script) of the WinGet,
app and Windows Update tools. The full tool set is part of the private ITCC server. Do not edit these here: they are
replaced from the server's repository at every publish.
