# OmenFans

Petit outil Windows pour PC portables HP OMEN : il affiche la température du processeur et de la carte graphique, et règle leurs ventilos. Rien d'autre.

<img src="docs/screenshot.png" width="474" alt="Fenêtre d'OmenFans en mode manuel">

## Utilisation

Télécharge `OmenFans.exe` depuis la page [Releases](../../releases/latest) et lance-le. Il n'y a rien à installer. Windows demande les droits administrateur, car le BIOS HP les exige. L'exe n'est pas signé : SmartScreen peut afficher un avertissement.

- **Auto** : le PC gère les ventilos tout seul.
- **Manuel** : un curseur par ventilo.
- **Max** : ventilos à fond.

Fermer la fenêtre remet le mode Auto. Laisse-la ouverte ou réduite pour garder un réglage.

## Sécurités

- En manuel, les ventilos passent à fond si le processeur atteint 95 °C ou la carte graphique 87 °C, ou si la température du processeur devient illisible. Le réglage revient une fois le PC refroidi.
- Si l'outil plante, le BIOS reprend la main tout seul (au bout de 2 minutes sur le modèle testé).

## Compatibilité

Testé uniquement sur un **OMEN 15-en1xxx** (carte 88D1, Ryzen 5 5600H, RTX 3060). D'autres OMEN peuvent fonctionner, sans garantie. Il faut un processeur AMD avec graphismes intégrés et une carte NVIDIA pour lire les températures.

À utiliser à tes risques. Ne le lance pas en même temps qu'OmenMon ou OMEN Gaming Hub.

## Fonctionnement

Aucun pilote noyau : les ventilos passent par l'interface WMI du BIOS HP, les températures par les pilotes AMD (ADL) et NVIDIA (NVML) déjà installés.

## Compiler

`build.cmd` produit `OmenFans.exe` avec le compilateur C# fourni avec Windows. `test.cmd` lance les tests de logique, sans toucher aux ventilos.

## Crédits

Les commandes du BIOS HP ont été identifiées grâce au projet [OmenMon](https://github.com/OmenMon/OmenMon). Projet indépendant, sans lien avec HP.
