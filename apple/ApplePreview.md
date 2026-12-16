# Apple client preview

## Reply delivery

The composer reserves its session before starting a send. A reply cannot move to a replacement connection. A queued result counts as acceptance for replies only. If the host cannot confirm a send, the composer keeps the text and requires confirmation to repeat it. An interrupted notification action reports uncertainty once dispatch starts.

## Queue copies

The app checks incoming prompts against local copies even when you are viewing another session. A copy expires when its session leaves both the active list and the 20 most recently ended sessions.

A session can keep its accepted messages in memory while the host holds them. Queue reads are scoped to the current connection. Reading a preview or removing a local copy never sends or withdraws a message.
