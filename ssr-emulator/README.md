# Emulador de Sistema de Supervisão Remota (SSR / SSTP) — Daruma TIP-200

Emulador completo do **Sistema de Supervisão Remota (SSR / SSTP)** baseado no **Manual Técnico do Telefone Público a Cartão Daruma TIP-200 (DMT 289-002)** e na arquitetura **CPqD Supervisão Remota (1200 bps)**, equipado com **Gateway de Modem Serial (COMx)** e **Laboratório Sniffer de Engenharia Reversa** para conectar e diagnosticar um telefone público físico real em bancada.

---

## Como Iniciar

No PowerShell (Windows), execute:

```powershell
cd "c:\Users\Renato\Desktop\Sistema de Supervisão\ssr-emulator"
.\start.ps1
```

Depois abra o navegador em: **http://127.0.0.1:8088**

---

## O que está implementado

1. **Gateway de Modem Analógico Real (`app/modem_gateway.py`):**
   - Conexão via porta serial (`COMx`) usando `pyserial`, com monitoramento em tempo real dos pinos RS-232 (`CD`, `RI`, `DSR`, `CTS`).
   - **6 Perfis AT prontos para 1200 bps** (ITU V.22 1200 bps Full-Duplex sem V.42/MNP, USR/Conexant `&Q0/&N2`, ITU V.23 1200/75, Bell 212A, ITU V.21 300 bps e Auto-negociação segura).
   - Auto-atendimento configurável (`RING` → `ATA` → `CONNECT`), desligamento (`+++` / `ATH0` / DTR) e chamada ativa (`ATDT` para comunicação **Tipo 07** por iniciativa do SSR).
   - **Modo Virtual (Loopback)** para testar todo o sistema no PC sem precisar de modem físico.

2. **Laboratório Sniffer & Engenharia Reversa (`app/protocol_analyzer.py` + `app/protocol_engine.py`):**
   - **Modo Sniffer Passivo:** grava byte-a-byte com timestamp em milissegundos tudo o que o TIP-200 transmite após o `CONNECT 1200`, exportável em JSON para análise detalhada.
   - **Detecção automática em tempo real:** delimitadores (`STX/ETX`, `DLE`, `HDLC 0x7E`, `ENQ/ACK/NAK/EOT`), strings ASCII, números em BCD, checagem de paridade **7E1 / 7O1** e verificação automática de **LRC/XOR, SUM-8 e CRC-16 (CCITT, XMODEM, MODBUS, IBM, X-25)**.
   - **Transmissor Manual (Hex/ASCII)** e **Modo Auto-Resposta** com regras configuráveis (`on_connect`, `contains_hex`, `starts_with_hex`, `on_idle_ms`) para testar handshakes rapidamente antes do timeout do telefone.

3. **Base de Dados SSR (`app/database.py` — SQLite):**
   - Cadastro de **Terminais TPCI** (número da linha, nº série, CNL, status `pendente / instalado / desativado / fora_de_operacao`, modo `autotarifado / teletarifado`, exibição `unidades / moeda`, mídia de 16 caracteres, teclas `F1–F3`, versão EPROM, nº sequencial e contadores).
   - Cadastro de **Técnicos** no padrão de 10 dígitos (`6 dígitos código + 4 dígitos senha`).
   - **Tabelas de Tarifação**, prefixos gratuitos (`0800, 190, 192, 193...`), bilhetes de chamadas e histórico completo de sessões.

4. **Simulador Virtual Daruma TIP-200 (`app/tip200_simulator.py`):**
   - Display LCD 2×16 virtual reproduzindo `FORA DE OPERAÇÃO`, `AUTO-TESTE`, `AGUARDE ... 00`, `INICIANDO TABELA...`, `RECEBENDO TABELA XX %`, `INSTALAÇÃO OK`, `DESATIVAÇÃO OK` e mensagens de rejeição (`TÉCNICO INVÁLIDO`, `NÃO CADASTRADO`, `EST. SSTP INVÁLIDO`, etc.).

---

## Roteiro Prático para Conectar o TIP-200 Físico na Bancada

### 1. Requisitos Elétricos (Manual DMT 289-002, Seção 2.1)
- **Tensão da linha:** 44 VDC a 52 VDC (faixa operacional aceita: 30 VDC a 104 VDC).
- **Corrente de enlace:** 20 mA a 70 mA (ponte de 2 × 250 Ω).
- **Polaridade na entrada:** Indiferente (fios A/B).
- **Sinalização de cobrança (se operar como Teletarifado):** Inversão de polaridade (≥ 600 ms) ou pulso 12 kHz (≥ 90 ms). Em bancada, recomenda-se programar como **Autotarifado** no SSR (basta sinal de atendimento).

### 2. Ligação Recomendada
- **TIP-200** → Ramal **101** de um PABX analógico (ex.: Intelbras Modulare/Conecta) ou porta FXS de um ATA VoIP.
- **Modem Analógico USB/Serial 56k** (conectado ao PC) → Ramal **200** do mesmo PABX.

### 3. Capturando os Primeiros Pacotes Reais (Engenharia Reversa)
1. Inicie o emulador e deixe o **Motor SSR** em **`Sniffer Passivo`**.
2. Conecte o modem na porta `COMx` usando o perfil **`ITU V.22 — 1200 bps Full-Duplex`**.
3. No TIP-200 físico:
   - Segure a tecla de volume (**F4**) e tire o monofone do gancho → `IDENT. TÉCNICO`.
   - Digite o registro de 10 dígitos → selecione **`AUTO-TESTE`** e verifique `MODEM OK`.
   - Depois selecione **`INSTALAÇÃO`** → `TERMINAL TPCI` = `101` → `TERMINAL SSTP` = `200` → acione o gancho (`AGUARDE ... 00`).
4. Observe o display do TIP-200:
   - Se aparecer **`SSTP NÃO RESPONDE`**: verifique se o modem recebeu `RING` no Console AT e respondeu `ATA`.
   - Se aparecer **`FALHA DE ENLACE`**: os modems não fecharam portadora — troque o perfil de modulação (tente `USRobotics/Conexant &Q0`, `V.23`, `Bell 212A` ou `V.21`) até ver `CONNECT` no Console AT.
   - Se aparecer **`FALHA DE PROTOCOLO`**: **excelente!** O enlace físico 1200 bps funcionou e os bytes enviados pelo TIP-200 estarão gravados no Sniffer. Clique em **Exportar Captura JSON** — com esses bytes reais conseguimos implementar o driver definitivo do protocolo CPqD no `app/protocol_engine.py`!
