# Third-party notices

MiniDesk uses Microsoft .NET 10 and Windows Desktop Runtime when distributed self-contained. Runtime license/third-party notice files supplied by the .NET SDK must be retained in release packages. Microsoft runtime source is licensed under MIT and includes components with additional notices; see the bundled runtime files and https://github.com/dotnet/runtime/blob/main/LICENSE.TXT and https://github.com/dotnet/wpf/blob/main/LICENSE.TXT.

Windows WTS, mstscax/RDP ActiveX and Win32 are operating-system components, not copied into MiniDesk. Windows licensing and edition limitations still apply.

xUnit and Microsoft.NET.Test.Sdk are build/test-only dependencies; their packages are not included in the application bundle. Inno Setup is an optional build-time compiler; its applicable license must be reviewed before commercial use. It is not bundled as a compiler with MiniDesk.

BetterGI (GPL-3.0) and LocalRDP (MIT) were researched; their source/binaries are not included in the product. No GPL implementation was copied. Research clones, tests, credentials, certificates and developer tooling are excluded from release packages.

MiniDesk's own source-code distribution license has not been selected by the project owner. No open-source license grant is implied by this notice. This remains a formal public-release checklist item.
