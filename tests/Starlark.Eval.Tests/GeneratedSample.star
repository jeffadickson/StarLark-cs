# Sample build-time validated Starlark script consumed by Starlark.Generator.
def add_scaled(a, b, scale):
    return (a + b) * scale

VALUE = add_scaled(3, 4, 6)
