#!/usr/bin/env python3
"""Writes a one-convolution ONNX model (x [1,3,32,32] -> y [1,8,32,32]) with no dependencies."""
import struct
import sys


def varint(value):
    out = bytearray()
    while True:
        byte = value & 0x7F
        value >>= 7
        out.append(byte | (0x80 if value else 0))
        if not value:
            return bytes(out)


def field(number, payload):
    """A length-delimited field: bytes, strings and nested messages."""
    if isinstance(payload, str):
        payload = payload.encode()
    return varint(number << 3 | 2) + varint(len(payload)) + payload


def integer(number, value):
    return varint(number << 3) + varint(value)


def value_info(name, shape):
    dims = b"".join(field(1, integer(1, d)) for d in shape)
    tensor_type = integer(1, 1) + field(2, dims)  # elem_type FLOAT, shape
    return field(1, name) + field(2, field(1, tensor_type))


def float_tensor(name, shape, values):
    dims = b"".join(integer(1, d) for d in shape)
    return dims + integer(2, 1) + field(8, name) + field(9, struct.pack(f"<{len(values)}f", *values))


def ints_attribute(name, values):
    return field(1, name) + b"".join(integer(8, v) for v in values) + integer(20, 7)  # type INTS


CHANNELS_IN, CHANNELS_OUT, SIZE = 3, 8, 32
weight_count = CHANNELS_OUT * CHANNELS_IN * 3 * 3
weights = [((i * 37) % 23 - 11) / 40 for i in range(weight_count)]
bias = [(i - 4) / 10 for i in range(CHANNELS_OUT)]

conv = (field(1, "x") + field(1, "w") + field(1, "b") + field(2, "conv") + field(3, "conv") + field(4, "Conv")
        + field(5, ints_attribute("kernel_shape", [3, 3])) + field(5, ints_attribute("pads", [1, 1, 1, 1])))
relu = field(1, "conv") + field(2, "y") + field(3, "relu") + field(4, "Relu")

graph = (field(1, conv) + field(1, relu) + field(2, "tiny_conv")
         + field(5, float_tensor("w", [CHANNELS_OUT, CHANNELS_IN, 3, 3], weights))
         + field(5, float_tensor("b", [CHANNELS_OUT], bias))
         + field(11, value_info("x", [1, CHANNELS_IN, SIZE, SIZE]))
         + field(12, value_info("y", [1, CHANNELS_OUT, SIZE, SIZE])))

model = integer(1, 8) + field(2, "npu-probe") + field(7, graph) + field(8, field(1, "") + integer(2, 17))

with open(sys.argv[1], "wb") as out:
    out.write(model)
