# Contributing to CastScreen

Thanks for helping! Bug reports, translations and code are all welcome.

- **Questions:** use [Discussions](https://github.com/rongf/CastScreen/discussions), not issues.
- **Bugs and ideas:** open an [issue](https://github.com/rongf/CastScreen/issues/new/choose) using the form.
- **Security problems:** report them privately — see [SECURITY.md](SECURITY.md).

## Making a change

1. Fork the repository and create a branch from `main`.
2. Build and run it — see "Requirements to develop" in the [README](README.md#requirements-to-develop):
   ```powershell
   dotnet run --project src\CastScreen
   ```
3. Keep the change focused; one pull request per fix or feature.
4. Test it with a real device where it matters (AirPlay: iPhone / iPad; DLNA: a phone app with a cast button),
   and say how you tested it in the pull request.
5. Open a pull request against `main`. The CI build must pass and the maintainer reviews every pull request.

The build must have **no warnings** (CI builds with `-warnaserror`).

## UI text and translations

All UI text lives in `src/CastScreen/Localization/Strings.<language>.xaml`.

- New text: add the same key to **every** language file (an English placeholder is fine for languages you
  don't speak). CI checks that all files have the same keys.
- Improving a translation: edit that language's file. Only Simplified Chinese and English have been reviewed
  so far, so corrections from native speakers are especially welcome.
- New language: copy `Strings.en.xaml` to `Strings.<code>.xaml`, translate it, and register it in
  `Languages` in `Loc.cs` (sorted by the language's own name).

## License of contributions

CastScreen is licensed under [GPL-3.0-or-later](LICENSE). By submitting a pull request you agree that your
contribution is licensed under the same terms.

## Code of conduct

Please follow the [Code of Conduct](CODE_OF_CONDUCT.md).
