using System.Collections.Generic;
using UnityEngine;
using XNode;

namespace MultiplayerARPG
{
    [CreateAssetMenu(fileName = GameDataMenuConsts.NPC_DIALOG_GRAPH_FILE, menuName = GameDataMenuConsts.NPC_DIALOG_GRAPH_MENU, order = GameDataMenuConsts.NPC_DIALOG_GRAPH_ORDER)]
    public class NpcDialogGraph : NodeGraph
    {
        public List<BaseNpcDialog> GetDialogs()
        {
            List<BaseNpcDialog> dialogs = new List<BaseNpcDialog>();
            if (nodes != null && nodes.Count > 0)
            {
                for (int i = 0; i < nodes.Count; ++i)
                {
                    // A graph can retain a missing node reference when an asset is
                    // moved or a sub-asset is deleted.  Ignore it so spawning one
                    // NPC cannot abort map loading for every client.
                    Node node = nodes[i];
                    if (node == null)
                        continue;

                    BaseNpcDialog dialog = node as BaseNpcDialog;
                    if (dialog == null)
                        continue;

                    node.name = name + " " + i;
                    dialogs.Add(dialog);
                }
            }
            return dialogs;
        }
    }
}
