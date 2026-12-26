# keygen

Makes the license keys the brain checks. It is for whoever issues licenses, and is in no release.

```sh
cd tools/license-keygen
dotnet run -- init --out keys/production.private.pem --pub keys/production.public.pem
dotnet run -- mint --key keys/production.private.pem --tier supporter --to "Alex"
dotnet run -- verify --pub keys/production.public.pem --license LIC1-...
```

`init` prints the lines to put into `BotBrain.Core/Licensing/LicenseVerifier.cs`. Until that is done, the program checks
licenses with a development key.

- **Keep the private key safe.** Whoever has it can make licenses, and without it you can make no more that work. Make it on
  a computer that is not a server, and keep a copy offline. `*.private.pem` and `keys/` are ignored by Git.
- **A name on a license is the buyer's own.** Ask what they want it to say, and do not put an email address there.
- Personal and supporter licenses are for life: leave `--exp` out.

## Selling keys

A shop (Polar.sh, Lemon Squeezy, Stripe) calls a small web hook of yours when somebody has paid. The hook:

1. checks the shop's signature on the call, and that this order has not been served yet;
2. runs `keygen mint --key ... --tier ... --to "<the name they chose>" --id "<order number>" --json`, with every value as an
   argument of its own, never put together into one line for a shell;
3. sends the `key` of what it prints to the buyer.

`--json` prints one line: `{"key":"LIC1-...","id":"...","tier":"supporter","to":"Alex","issued":"2026-12-26","expires":null}`.
