"""Extract a signed, connected FlyWire v783 subgraph from Shiu et al.'s parquet."""
import argparse
from pathlib import Path
import struct

import numpy as np
import pyarrow.parquet as parquet


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('connectivity', type=Path)
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    fields = ['Presynaptic_Index', 'Postsynaptic_Index', 'Excitatory x Connectivity', 'Presynaptic_ID']
    arrays = [column.to_numpy() for column in parquet.read_table(args.connectivity, columns=fields).columns]
    pre, post, signed, root = arrays
    strong = (abs(signed) >= 6) & (pre != post)
    source, target, weight = pre[strong], post[strong], signed[strong]
    size = int(max(pre.max(), post.max())) + 1
    selected = np.zeros(size, dtype=bool)
    affinity = np.bincount(source, weights=abs(weight), minlength=size)
    seed = int(affinity.argmax())
    affinity.fill(0)
    outgoing = np.argsort(source, kind='stable')
    incoming = np.argsort(target, kind='stable')
    out_keys, in_keys = source[outgoing], target[incoming]
    order = [seed]
    for index in range(255):
        node = order[index]
        selected[node] = True
        for keys, indexes, neighbors in ((out_keys, outgoing, target), (in_keys, incoming, source)):
            start, end = np.searchsorted(keys, [node, node + 1])
            adjacent = indexes[start:end]
            np.add.at(affinity, neighbors[adjacent], np.minimum(abs(weight[adjacent]), 60))
        affinity[selected] = -1
        order.append(int(affinity.argmax()))
    selected[order[-1]] = True
    mapping = np.full(size, -1, dtype=np.int32)
    mapping[order] = np.arange(len(order))
    keep = selected[pre] & selected[post] & (signed != 0) & (pre != post)
    edges = sorted(zip(mapping[pre[keep]], mapping[post[keep]], signed[keep]))
    root_ids = np.zeros(size, dtype=np.int64)
    root_ids[pre] = root
    post_table = parquet.read_table(args.connectivity, columns=['Postsynaptic_ID']).column(0).to_numpy()
    root_ids[post] = post_table
    assert np.all(root_ids[order] > 0) and min(edge[2] for edge in edges) < 0
    with args.output.open('wb') as file:
        file.write(struct.pack('<4sii', b'FLY1', len(order), len(edges)))
        for root_id in root_ids[order]:
            file.write(struct.pack('<q', root_id))
        for start, end, synapses in edges:
            file.write(struct.pack('<HHi', start, end, synapses))
    print(f'{len(order)} neurons, {len(edges)} signed connections, '
          f'{sum(edge[2] < 0 for edge in edges)} inhibitory connections')


if __name__ == '__main__':
    main()
