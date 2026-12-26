# Desenvolvimento

## Como a medição funciona

TOPS = trilhões de operações por segundo. Cada multiplicação com soma (MAC) conta como 2 operações.

- **CPU:** núcleos de cálculo gerados em código de máquina, um por thread lógica. O pico usa só registradores; a matriz lê painéis em cache, como uma biblioteca de álgebra linear.
- **GPU, via principal:** `VK_KHR_cooperative_matrix`, que aciona as unidades matriciais. O programa ensaia as variantes que o driver oferece e mede a mais rápida.
- **GPU sem unidades matriciais:**
  - no Windows, DirectML. Não há medida de pico, e o TOPS equivalente passa a ser o da matriz INT8;
  - no Linux, um shader comum com produto escalar INT8 (`OpSDot`), que mede pico e matriz, sem FP16.

Cada valor é uma mediana: de três amostras de 1 s na CPU e de todos os lotes de ~100 ms na GPU. Uma amostra do produto calculado na GPU, e os núcleos de CPU antes de medir, são conferidos com a mesma conta em C#; se não bater, aparece um erro em vez de um número.

## Particularidades conhecidas

- O DirectML não chegou aos Tensor Cores na RTX 4060 Ti (11,6 TOPS em FP16, contra 52 pelo Vulkan). Por isso ele é só alternativa.
- Com o driver NVIDIA 621.47, shaders repetidos sofriam pausas de 1 a 4 s no teste de matriz. Cada medição gera um shader inédito, e a mediana dos lotes absorve pausas isoladas. A causa exata não foi encontrada.
- O tamanho da matriz (1024, 2048 ou 4096) depende de um ensaio curto, para que nenhuma execução chegue perto do limite de 2 s do Windows.

## Idiomas

Português quando o sistema está em português; inglês nos demais. A variável `TOPIMETRO_LANG` (`pt` ou `en`) força o idioma. Todo texto novo entra nos dois, com `L.T("português", "english")`.

## Opções de teste (Linux)

- `--no-matrix-units` (ou `--sem-matricial`): usa o shader de produto escalar mesmo em placas com unidades matriciais.
- `--software-gpu` (ou `--gpu-por-software`): inclui o Vulkan por CPU (llvmpipe) na lista.

## Código

| Arquivo | Conteúdo |
|---|---|
| `CpuBench.cs`, `Assembler.cs` | Núcleos de CPU, gerados em código de máquina porque o .NET Framework não expõe VNNI |
| `VulkanBench.cs`, `VulkanShader.cs` | GPU pelo Vulkan; os shaders SPIR-V são gerados pelo programa |
| `GpuBench.cs` | Só Windows: lista de GPUs e a via DirectML |
| `GpuCommon.cs` | Matrizes de teste, conferência e cronometragem |
| `Runner.cs` | Ordem das medições, relatório e tabela de NPUs |
| `Scene.cs` | Conteúdo da janela, comum aos dois sistemas |
| `Language.cs` | Escolha do idioma |
| `MainForm.cs`, `LinuxWindow.cs` | Janela do Windows (WinForms) e do Linux (GTK 3) |

A versão Windows roda no .NET Framework 4.8, que já vem com o sistema. A do Linux leva o .NET junto (licença MIT).
