# Topímetro

**English** | [Português](#português)

Topímetro measures how many TOPS your CPU and GPU deliver, using the same convention vendors use to advertise NPUs, and shows where they would rank among the NPUs on the market.

- INT8 TOPS, counting each multiply-accumulate as 2 operations
- CPU: AVX-512 VNNI, AVX-VNNI or AVX2, on all cores
- GPU: Tensor Cores and other matrix units through Vulkan, with fallbacks for GPUs without them
- Windows and Linux, nothing to install, no account, no network access
- Interface in English and Portuguese, following the system language

![Topímetro window](imagens/window-en.png)

### Download and use

Get the latest version from [Releases](../../releases).

- **Windows 10/11 x64:** open `Topimetro.exe` and click **Measure**. To save a report without opening the window: `.\Topimetro.exe --report result.txt`
- **Linux x64 (glibc, GTK 3, Vulkan 1.3):**

  ```bash
  tar xzf topimetro-linux-x64.tar.gz
  ./topimetro/topimetro                 # window
  ./topimetro/topimetro --report        # report in the terminal
  ```

A run puts full load on the CPU and GPU for up to about a minute. Close games and heavy programs first and, on a laptop, plug it in.

### What the numbers mean

| Measurement | Meaning |
|---|---|
| **Equivalent TOPS** (INT8 peak) | Arithmetic ceiling, with data already in registers. This is the number to compare with an NPU's advertised TOPS. |
| **Full matrix** | Matrix multiplication including memory access. Closer to what an AI model can use. |
| **FP16** (GPU only) | The same measurements in 16-bit floating point, where supported. |

Measured so far:

| Device | System | Equivalent TOPS |
|---|---|---|
| NVIDIA GeForce RTX 4060 Ti | Windows 11 | 188 |
| Intel Iris Xe (Core i5-1240P) | Fedora 45 | 6.35 |
| AMD Ryzen 5 7600 | Windows 11 | 3.7 |
| AMD Radeon Graphics (Ryzen 5 7600) | Windows 11 | 2.6 |
| Intel Core i5-1240P | Fedora 45 | 2.5 |

### Limits of the comparison

- NPU values are the ones advertised by the vendors; yours are measured.
- TOPS says nothing about power: an NPU delivers its number on a few watts, while a discrete GPU can draw over 150 W.
- NVIDIA's advertised "AI TOPS" usually assume sparse matrices, which doubles the number. This program uses dense ones.
- It does not measure the NPU itself.

### Build

Requires the .NET 10 SDK. Both versions can be built on Windows.

```powershell
dotnet build src\Topimetro.csproj -c Release -f net48
dotnet publish src\Topimetro.csproj -c Release -f net10.0 -r linux-x64
```

How it works and the code layout are described in [DESENVOLVIMENTO.md](DESENVOLVIMENTO.md) (in Portuguese). Results from other hardware and bug reports are welcome in [Issues](../../issues). Licensed under the [GNU GPL v3](LICENSE), without warranty of any kind.

---

## Português

O Topímetro mede quantos TOPS a CPU e a GPU do seu computador entregam, na mesma convenção que os fabricantes usam para anunciar NPUs, e mostra onde elas ficariam entre as NPUs do mercado.

- TOPS em INT8, contando cada multiplicação com soma como 2 operações
- CPU: AVX-512 VNNI, AVX-VNNI ou AVX2, em todos os núcleos
- GPU: Tensor Cores e outras unidades matriciais pelo Vulkan, com alternativas para placas que não as têm
- Windows e Linux, sem instalação, sem conta e sem acesso à rede
- Interface em português e inglês, conforme o idioma do sistema

![Janela do Topímetro](imagens/janela.png)

### Baixar e usar

Baixe a versão mais recente em [Releases](../../releases).

- **Windows 10/11 x64:** abra `Topimetro.exe` e clique em **Medir**. Para gravar um relatório sem abrir a janela: `.\Topimetro.exe --relatorio resultado.txt`
- **Linux x64 (glibc, GTK 3, Vulkan 1.3):**

  ```bash
  tar xzf topimetro-linux-x64.tar.gz
  ./topimetro/topimetro                 # janela
  ./topimetro/topimetro --relatorio     # relatório no terminal
  ```

A medição põe carga total na CPU e na GPU por até cerca de um minuto. Feche jogos e programas pesados antes e, no notebook, use a tomada.

### O que os números significam

| Medida | Significado |
|---|---|
| **TOPS equivalente** (pico INT8) | Teto de cálculo, com os dados já nos registradores. É o número comparável ao TOPS anunciado de uma NPU. |
| **Matriz completa** | Multiplicação de matrizes com acesso à memória. Mais perto do que um modelo de IA consegue usar. |
| **FP16** (só GPU) | As mesmas medidas em ponto flutuante de 16 bits, quando a placa permite. |

Já medidos:

| Componente | Sistema | TOPS equivalente |
|---|---|---|
| NVIDIA GeForce RTX 4060 Ti | Windows 11 | 188 |
| Intel Iris Xe (Core i5-1240P) | Fedora 45 | 6,35 |
| AMD Ryzen 5 7600 | Windows 11 | 3,7 |
| AMD Radeon Graphics (Ryzen 5 7600) | Windows 11 | 2,6 |
| Intel Core i5-1240P | Fedora 45 | 2,5 |

### Limites da comparação

- O valor das NPUs é o anunciado pelo fabricante; o do seu computador é medido.
- TOPS não considera consumo: uma NPU entrega o valor dela com poucos watts, e uma GPU dedicada pode passar de 150 W.
- O "AI TOPS" anunciado pela NVIDIA costuma supor matrizes esparsas, o que dobra o número. Aqui a conta é densa.
- O programa não mede a NPU.

O funcionamento e a organização do código estão em [DESENVOLVIMENTO.md](DESENVOLVIMENTO.md). Resultados de outros computadores e relatos de problemas são bem-vindos em [Issues](../../issues). Licença: [GNU GPL v3](LICENSE), sem garantia de nenhum tipo.
