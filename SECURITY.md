# Security policy

LanScreen is intended for use on a trusted local network. Do not expose it to the public internet or configure port forwarding for its streaming and discovery ports.

- Keep `secret.key`, `signing.keystore`, generated `Secret.java`, and the generated TV APK private. The APK contains the pairing key.
- If a pairing key is exposed, delete `secret.key`, rebuild both components, restart the server and reinstall the TV APK.
- Do not change public Wi-Fi networks to private. Only grant firewall access to your trusted home network.
- The Android signing keystore uses a default build-script password; protect the keystore file itself.
- The custom protocol has not undergone an independent security audit. FFmpeg/JDK fallback downloads may not be hash-verified; inspect build dependencies before running them.

If you find a vulnerability, please use GitHub private vulnerability reporting if enabled. Otherwise, contact the maintainer privately before posting details publicly. Do not include keys, APKs or personal information in a public issue.
