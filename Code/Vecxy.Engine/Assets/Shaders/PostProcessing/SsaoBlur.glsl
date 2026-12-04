#type vertex
#version 330 core
layout(location = 0) in vec2 aPosition;
layout(location = 1) in vec2 aTexCoord;
uniform mat4 uTransform;
out vec2 vTexCoord;
void main() { vTexCoord = aTexCoord; gl_Position = uTransform * vec4(aPosition, 0.0, 1.0); }
#type fragment
#version 330 core
in vec2 vTexCoord;
out vec4 oColor;

uniform sampler2D uAo;
uniform sampler2D uDepth;
uniform vec2 uResolution;
uniform vec2 uAxis;
uniform vec2 uNearFar;
uniform int uOrthographic;
uniform float uSharpness;
float linearDepth(vec2 uv)
{
    float d = texture(uDepth, uv).r;
    if (uOrthographic != 0) return mix(uNearFar.x, uNearFar.y, d);
    return uNearFar.x * uNearFar.y / mix(uNearFar.y, uNearFar.x, d);
}
void main()
{
    float center = linearDepth(vTexCoord);
    float total = 0.0, weightSum = 0.0;
    for (int i = -4; i <= 4; ++i)
    {
        vec2 uv = vTexCoord + uAxis * float(i) / uResolution;
        if (any(lessThan(uv,vec2(0))) || any(greaterThan(uv,vec2(1)))) continue;
        float weight = exp(-float(i*i) / 8.0 - abs(linearDepth(uv) - center) * uSharpness);
        total += texture(uAo, uv).r * weight;
        weightSum += weight;
    }
    oColor = vec4(vec3(total / max(weightSum, 1e-6)), 1.0);
}
