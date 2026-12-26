<!-- Before the first public release: have the licensor's name and the commercial terms checked, then go through the list at the end. -->
# Licensing

BotBrain is under the **Source First License 1.1**: [LICENSE.txt](LICENSE.txt) is what counts, and this page says in
plain words what it comes to.

## For yourself: everything, on your honor

- You can read all of the source, change it and build it.
- Personal, hobby and research use is free, with **every feature unlocked**. There is no DRM, no time limit and nothing
  that calls home.
- If you like it and use it often, you can buy a **lifetime license**, personal or supporter. It pays for further
  development and takes the reminders away. It changes nothing else.

A license is a key. Enter it in the viewer, or start the Host with `--license-key`, or put it in `BOTBRAIN_LICENSE_KEY`.
It is checked on your computer, without a network.

## In a company or a product: ask first

The license covers non-commercial use only. You need a **commercial license** from the licensor to put this into a game or another
product you sell, to use it in a studio's work, or to run it as part of a paid service.

Write to: <https://example.invalid/botbrain/commercial>
<!-- TODO(release): the final address -->

## Passing it on

You may give copies and changed versions to others, free of charge and for non-commercial purposes. When you do:

- include [LICENSE.txt](LICENSE.txt), and leave the copyright and license notices as they are;
- say clearly that you changed it, if you did;
- leave what has to do with paying for it as it is and in plain sight: the reminders, the links, and the place to enter a
  license key.

Versions published before 2026-12-26 came under the MIT license, and copies of those stay under it.

## Other people's work in here

[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) lists it. All of it is under permissive licenses, and keeps its own.

<!--
Release checklist: replace these in one pass before the first public release.
1. The licensor's legal name, in place of "The Project Authors": in LICENSE.txt of BotBrain and of BotAgent (twice in each), and
   ProductBrand.LicensorName (BotBrain.Core/ProductBrand.cs).
2. The product's final name, if it changes: ProductBrand.cs says how.
3. The checkout address (ProductBrand.cs and the address above, in both repositories), and the production public key in
   BotBrain.Core/Licensing/LicenseVerifier.cs, made offline with tools/license-keygen.
-->
