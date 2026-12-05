# VramOC + GpuOC

Outils d'overclock / undervolt **NVIDIA** sans rien installer : mesure du débit réel et de l'intégrité de la VRAM (**VramOC**), stress test CUDA du core GPU (**GpuOC**), sauvegarde du résultat dans **MSI Afterburner**.

*English summary below.*

## Programmes

| Programme | Rôle |
|-----------|------|
| `VramOC` | Overclock mémoire : mesure le débit réel et vérifie les données (la GDDR6 corrige ses erreurs, donc un OC trop haut ne plante pas, il fait juste baisser le débit). Mode manuel ou auto. |
| `GpuOC` | Overclock / undervolt du core : stress test CUDA comparé à une référence calculée au stock. Modes Auto OC, Auto UV, Manuel. |
| `OcStatus` | Lecture seule : indique si un OC VRAM / core est actif et si Afterburner applique un profil au démarrage. |
| `OcApply` | Applique un réglage (`--mem`, `--core`, `--lock`) au démarrage de Windows. |

Le détail complet des modes est dans [LISEZMOI.txt](LISEZMOI.txt) (FR + EN).

## Compilation

Aucune installation : le compilateur C# fourni avec Windows suffit.

```
build.bat
```

Génère `VramOC.exe`, `GpuOC.exe`, `OcStatus.exe` et `OcApply.exe`.

## Utilisation

1. Dans MSI Afterburner, clique sur **Reset** avant de tester.
2. Lance `VramOC.exe` ou `GpuOC.exe`, choisis un mode (`L` change la langue FR/EN).
3. À la fin d'un mode auto, choisis le réglage, le profil Afterburner (1 à 5) et si le profil s'applique au démarrage de Windows. Une copie de l'ancien fichier de config est faite d'abord.

## Sécurité

- Les réglages d'origine sont restaurés à la fin, avec `Q`, Ctrl+C ou la fermeture de la fenêtre.
- En cas de plantage, les fichiers `*_a_restaurer.txt` permettent de restaurer au lancement suivant ; un redémarrage remet aussi le driver à zéro.
- Le test est court : joue 1 à 2 h avant de considérer un OC comme stable. Sinon, baisse l'offset de 15 à 30 MHz.
- **À utiliser à tes risques**, sur une carte NVIDIA, avec MSI Afterburner installé.

## English

VramOC measures real VRAM bandwidth and checks data integrity; GpuOC runs a CUDA stress test for core overclock / undervolt (auto OC, auto UV, manual); both can save the result as a MSI Afterburner profile. Build with `build.bat` (uses the C# compiler shipped with Windows). Original settings are restored on exit. Use at your own risk, and play 1-2 h before calling an OC stable.
