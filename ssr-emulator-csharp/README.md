# Emulador SSR / SSTP — Versão Desktop C# (Tema Clássico do Windows)

Aplicativo desktop nativo em **C# / .NET 8 WinForms** com visual **Tema Clássico do Windows (98/2000/NT)** (`VisualStyleState.NoneEnabled`, paleta cinza `#D4D0C8` / azul `#0A246A`, controles 3D nativos e visor LCD clássico Daruma TIP-200).

## Como compilar e executar

```powershell
cd "c:\Users\Renato\Desktop\Sistema de Supervisão\ssr-emulator-csharp"
dotnet run
```

Ou clique diretamente no executável gerado após compilar (`dotnet build -c Release`) em:
`bin\Release\net8.0-windows\SsrEmulator.exe`

## Recursos

- **Modem Serial (COMx) + Modo Virtual Loopback** com 6 perfis AT 1200 bps (`ITU V.22`, `USR &Q0/&N2`, `ITU V.23 1200/75`, `Bell 212A`, `ITU V.21 300`, `Auto`).
- **Sniffer em Tempo Real + Analisador de CRC/Framing/Paridade 7E1** com exportação de capturas em JSON.
- **Regras de Auto-Resposta** para testes interativos de handshake na bancada.
- **Base SSR persistente (`data/ssr_data.json`)** com Terminais TPCI, Técnicos (6+4 dígitos), Tabelas de Tarifação, Bilhetes e Sessões.
- **Simulador Daruma TIP-200 Virtual** integrado para testar tudo sem modem físico.
